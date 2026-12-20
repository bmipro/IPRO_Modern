using System;
using System.Collections.Generic;
using System.Linq;

namespace IPRO.Entities;

// 730 (the owner, 2026-12-20: "serving almost every vertical at the signup ... a plumber approaches the site tells the
// system what their vertical is or still pick from a vast list"): what a person calls their own line of work. It is
// NOT the edition: AgentUser.BusinessType stays one of the four editions and still decides the starter pages, forms,
// articles and wording an account gets. A profession only names the work, for the pages the AI drafts and for iPro's
// own reading. Anything may be typed; the list is what the forms offer.
public static class Professions
{
    public const int MaxLength = 80;

    public const string Accountants = "Accountants";
    public const string InsuranceFinancial = "Insurance / Financial";
    public const string Mortgage = "Mortgage";
    public const string Generic = "Generic";

    // The edition's own professions come first in each form's list, then the rest by name.
    public static readonly IReadOnlyList<(string Name, string Edition)> Offered = new (string, string)[]
    {
        ("Accountant", Accountants), ("Bookkeeper", Accountants), ("Tax preparer", Accountants), ("Payroll service", Accountants),
        ("Financial adviser", InsuranceFinancial), ("Financial planner", InsuranceFinancial), ("Insurance adviser", InsuranceFinancial),
        ("Insurance broker", InsuranceFinancial), ("Investment adviser", InsuranceFinancial), ("Group benefits adviser", InsuranceFinancial),
        ("Mortgage broker", Mortgage), ("Mortgage agent", Mortgage),
        ("Appliance repair", Generic), ("Architect", Generic), ("Auto repair shop", Generic), ("Barber", Generic),
        ("Business consultant", Generic), ("Carpenter", Generic), ("Carpet cleaner", Generic), ("Caterer", Generic),
        ("Chiropractor", Generic), ("Cleaning service", Generic), ("Contractor", Generic), ("Counsellor", Generic),
        ("Dentist", Generic), ("Dietitian", Generic), ("Dog groomer", Generic), ("Dog trainer", Generic),
        ("Driving instructor", Generic), ("Electrician", Generic), ("Engineer", Generic), ("Event planner", Generic),
        ("Fitness trainer", Generic), ("Flooring installer", Generic), ("Florist", Generic), ("Funeral home", Generic),
        ("Graphic designer", Generic), ("Hair salon", Generic), ("Handyman", Generic), ("Heating and cooling", Generic),
        ("Home inspector", Generic), ("Home stager", Generic), ("Immigration consultant", Generic), ("Interior designer", Generic),
        ("IT support", Generic), ("Landscaper", Generic), ("Lawyer", Generic), ("Locksmith", Generic),
        ("Marketing consultant", Generic), ("Massage therapist", Generic), ("Mover", Generic), ("Music teacher", Generic),
        ("Notary", Generic), ("Optometrist", Generic), ("Painter", Generic), ("Paralegal", Generic),
        ("Pest control", Generic), ("Photographer", Generic), ("Physiotherapist", Generic), ("Plumber", Generic),
        ("Property manager", Generic), ("Psychologist", Generic), ("Real estate agent", Generic), ("Renovator", Generic),
        ("Roofer", Generic), ("Snow removal", Generic), ("Surveyor", Generic), ("Translator", Generic),
        ("Travel agent", Generic), ("Tutor", Generic), ("Veterinarian", Generic), ("Videographer", Generic),
        ("Web designer", Generic), ("Wedding planner", Generic), ("Window cleaner", Generic), ("Yoga studio", Generic),
    };

    // What is stored: one line, trimmed, no markup characters, at most MaxLength. Empty when nothing usable was given.
    public static string Clean(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return string.Empty;
        var kept = System.Text.RegularExpressions.Regex.Replace(typed, "<[^>]{0,100}>", " ");
        kept = new string(kept.Select(c => char.IsControl(c) ? ' ' : c).Where(c => c != '<' && c != '>' && c != '"' && c != '`').ToArray());
        kept = string.Join(" ", kept.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return kept.Length > MaxLength ? kept[..MaxLength].TrimEnd() : kept;
    }

    // The edition a profession sits on: the listed one, else Generic. A typed profession nobody listed is Generic.
    public static string EditionFor(string? profession)
    {
        var name = Clean(profession);
        foreach (var offered in Offered)
            if (string.Equals(offered.Name, name, StringComparison.OrdinalIgnoreCase)) return offered.Edition;
        return Generic;
    }

    public static IEnumerable<string> NamesFor(string? edition) =>
        Offered.Where(o => string.Equals(o.Edition, edition, StringComparison.OrdinalIgnoreCase)).Select(o => o.Name)
            .Concat(Offered.Where(o => !string.Equals(o.Edition, edition, StringComparison.OrdinalIgnoreCase)).Select(o => o.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
}
