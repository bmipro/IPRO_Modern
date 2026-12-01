using System.Text;

namespace IPRO.Entities;

// 683 (audit 2026-11-26, L01-03): the countries a client's record can carry, and what a typed country means.
//
// A client's Country was free text (and a free column in an import), and the tax on the adviser's invoices read
// it: anything not exactly "Canada" or "CA" was "outside Canada" and no tax was charged. "CAN", "CDN" or
// "Ontario, Canada" made untaxed invoices, recurring ones included, and the adviser owed tax they never collected.
//
// The owner's decision (2026-12-01, entry 20): Country is a pick-list from this one list; the spellings that
// clearly mean Canada are stored as "Canada"; and the tax rule (ClientInvoiceTaxRules) asks this file whether a
// country is Canada, a known other country, or neither. This file is the one place that knows any of it.
public static class ClientCountries
{
    public const string Canada = "Canada";
    public const string UnitedStates = "United States";

    // Chosen when the client's country is missing from the list. It is a country outside Canada to the tax rule.
    public const string Other = "Other";

    // The pick-list, in the order it is shown: Canada, the United States, the rest by name, then "Other".
    // (Read from PickList, which is filled at the end of this file: static fields are filled in the order written.)
    public static IReadOnlyList<string> All => PickList;

    // The spellings that clearly mean Canada: Canada, CA, CAN, CDN, in any capitals, with or without a full stop
    // at the end, and "<something>, Canada" (for example "Ontario, Canada"). Nothing else: a value this does not
    // name is left as it was typed. The one-time correction of stored rows (StartupSchemaRepair) is written to
    // match these same spellings.
    public static bool MeansCanada(string? country)
    {
        var typed = WithoutFullStop(country);
        if (typed.Length == 0) return false;
        if (CanadaWords.Contains(typed)) return true;
        var comma = typed.LastIndexOf(',');
        return comma >= 0 && string.Equals(typed[(comma + 1)..].Trim(), Canada, StringComparison.OrdinalIgnoreCase);
    }

    // What is stored for a typed country: "Canada" for a spelling that means it, otherwise the text as typed
    // (trimmed). Empty stays empty: the caller decides what a missing country is.
    public static string Normalize(string? country)
    {
        var typed = (country ?? string.Empty).Trim();
        return MeansCanada(typed) ? Canada : typed;
    }

    // 683 (L01-03, the review of 2026-12-01): "Ontario, Canada" is stored as "Canada". On a record with no
    // province those words were the only place that said Ontario, and without them the tax falls to the ADVISER's
    // own province (an Alberta adviser's Ontario client would be taxed 5 percent, not 13). So the province is kept
    // first: the code of the province a "<province>, Canada" country names ("Ontario, Canada" gives "ON"), or null
    // when the country is not of that form or what stands before the last comma is not one of the thirteen
    // ("Toronto, Canada", "Toronto, ON, Canada"). Read with the tax rule's own reading (CanadianProvinces).
    public static string? ProvinceNamedIn(string? country)
    {
        var typed = WithoutFullStop(country);
        var comma = typed.LastIndexOf(',');
        if (comma <= 0 || !string.Equals(typed[(comma + 1)..].Trim(), Canada, StringComparison.OrdinalIgnoreCase)) return null;
        var before = typed[..comma];
        return CanadianProvinces.IsOne(before) ? CanadianProvinces.Normalize(before) : null;
    }

    // The province to store beside a typed country: the one given, untouched, whenever there is one; when there is
    // none, the one the country names, if it names one. Call it BEFORE the country is normalised.
    public static string ProvinceFor(string? province, string? country) =>
        string.IsNullOrWhiteSpace(province) ? ProvinceNamedIn(country) ?? province ?? string.Empty : province;

    public static bool IsUnitedStates(string? country) => UnitedStatesNames.Contains(Key(country));

    // A country outside Canada that iPro knows: one on the list (the United States and "Other" included), or one
    // of the common other names for them ("USA", "UK", "Holland").
    public static bool IsKnownOther(string? country)
    {
        var key = Key(country);
        return key.Length > 0 && !MeansCanada(country) && KnownOthers.Contains(key);
    }

    // Canada or a known other country. A country that is neither is one the tax rule cannot read.
    public static bool IsRecognised(string? country) => MeansCanada(country) || IsKnownOther(country);

    // The list's own spelling of a country ("france" gives "France"), or null when it is not on the list.
    public static string? Listed(string? country)
    {
        var typed = (country ?? string.Empty).Trim();
        return typed.Length == 0 ? null : All.FirstOrDefault(c => string.Equals(c, typed, StringComparison.OrdinalIgnoreCase));
    }

    private static readonly HashSet<string> CanadaWords = new(StringComparer.OrdinalIgnoreCase) { "Canada", "CA", "CAN", "CDN" };

    private static string WithoutFullStop(string? country) => (country ?? string.Empty).Trim().TrimEnd('.').Trim();

    // For telling names apart: no full stops, single spaces, so "U.S.A." is "USA" and "St. Lucia" is "St Lucia".
    private static string Key(string? country)
    {
        var key = new StringBuilder();
        foreach (var ch in (country ?? string.Empty).Trim())
        {
            if (ch == '.') continue;
            if (char.IsWhiteSpace(ch))
            {
                if (key.Length > 0 && key[key.Length - 1] != ' ') key.Append(' ');
                continue;
            }
            key.Append(ch);
        }
        return key.ToString().Trim();
    }

    private static readonly HashSet<string> UnitedStatesNames = new(
        new[] { UnitedStates, "US", "USA", "United States of America", "America" }.Select(Key),
        StringComparer.OrdinalIgnoreCase);

    // Not Canada. In name order; "Other" is added after them.
    private static readonly string[] OtherCountries =
    {
        "Afghanistan", "Albania", "Algeria", "American Samoa", "Andorra", "Angola", "Anguilla", "Antigua and Barbuda",
        "Argentina", "Armenia", "Aruba", "Australia", "Austria", "Azerbaijan",
        "Bahamas", "Bahrain", "Bangladesh", "Barbados", "Belarus", "Belgium", "Belize", "Benin", "Bermuda", "Bhutan",
        "Bolivia", "Bosnia and Herzegovina", "Botswana", "Brazil", "British Virgin Islands", "Brunei", "Bulgaria",
        "Burkina Faso", "Burundi",
        "Cabo Verde", "Cambodia", "Cameroon", "Cayman Islands", "Central African Republic", "Chad", "Chile", "China",
        "Colombia", "Comoros", "Congo", "Cook Islands", "Costa Rica", "Cote d'Ivoire", "Croatia", "Cuba", "Curacao",
        "Cyprus", "Czechia",
        "Democratic Republic of the Congo", "Denmark", "Djibouti", "Dominica", "Dominican Republic",
        "Ecuador", "Egypt", "El Salvador", "Equatorial Guinea", "Eritrea", "Estonia", "Eswatini", "Ethiopia",
        "Falkland Islands", "Faroe Islands", "Fiji", "Finland", "France", "French Guiana", "French Polynesia",
        "Gabon", "Gambia", "Georgia", "Germany", "Ghana", "Gibraltar", "Greece", "Greenland", "Grenada", "Guadeloupe",
        "Guam", "Guatemala", "Guernsey", "Guinea", "Guinea-Bissau", "Guyana",
        "Haiti", "Honduras", "Hong Kong", "Hungary",
        "Iceland", "India", "Indonesia", "Iran", "Iraq", "Ireland", "Isle of Man", "Israel", "Italy",
        "Jamaica", "Japan", "Jersey", "Jordan",
        "Kazakhstan", "Kenya", "Kiribati", "Kosovo", "Kuwait", "Kyrgyzstan",
        "Laos", "Latvia", "Lebanon", "Lesotho", "Liberia", "Libya", "Liechtenstein", "Lithuania", "Luxembourg",
        "Macao", "Madagascar", "Malawi", "Malaysia", "Maldives", "Mali", "Malta", "Marshall Islands", "Martinique",
        "Mauritania", "Mauritius", "Mexico", "Micronesia", "Moldova", "Monaco", "Mongolia", "Montenegro", "Montserrat",
        "Morocco", "Mozambique", "Myanmar",
        "Namibia", "Nauru", "Nepal", "Netherlands", "New Caledonia", "New Zealand", "Nicaragua", "Niger", "Nigeria",
        "North Korea", "North Macedonia", "Norway",
        "Oman",
        "Pakistan", "Palau", "Palestine", "Panama", "Papua New Guinea", "Paraguay", "Peru", "Philippines", "Poland",
        "Portugal", "Puerto Rico",
        "Qatar",
        "Reunion", "Romania", "Russia", "Rwanda",
        "Saint Kitts and Nevis", "Saint Lucia", "Saint Pierre and Miquelon", "Saint Vincent and the Grenadines", "Samoa",
        "San Marino", "Sao Tome and Principe", "Saudi Arabia", "Senegal", "Serbia", "Seychelles", "Sierra Leone",
        "Singapore", "Sint Maarten", "Slovakia", "Slovenia", "Solomon Islands", "Somalia", "South Africa", "South Korea",
        "South Sudan", "Spain", "Sri Lanka", "Sudan", "Suriname", "Sweden", "Switzerland", "Syria",
        "Taiwan", "Tajikistan", "Tanzania", "Thailand", "Timor-Leste", "Togo", "Tonga", "Trinidad and Tobago", "Tunisia",
        "Turkey", "Turkmenistan", "Turks and Caicos Islands", "Tuvalu",
        "Uganda", "Ukraine", "United Arab Emirates", "United Kingdom", "Uruguay", "US Virgin Islands", "Uzbekistan",
        "Vanuatu", "Vatican City", "Venezuela", "Vietnam",
        "Yemen",
        "Zambia", "Zimbabwe"
    };

    // Other names people type for countries on the list. They are recognised, never offered.
    private static readonly string[] OtherNames =
    {
        "UK", "Great Britain", "Britain", "England", "Scotland", "Wales", "Northern Ireland",
        "The Netherlands", "Holland", "Czech Republic", "Russian Federation", "Korea", "Republic of Korea", "UAE",
        "Ivory Coast", "Burma", "Turkiye", "Viet Nam", "Macau", "Swaziland", "Cape Verde", "East Timor",
        "The Bahamas", "The Gambia", "Republic of Ireland", "People's Republic of China", "PRC", "Hong Kong SAR",
        "Brunei Darussalam", "Macedonia", "Bosnia", "Trinidad", "St Lucia", "St Kitts and Nevis",
        "St Vincent and the Grenadines", "St Pierre and Miquelon", "Holy See", "DRC", "Republic of the Congo"
    };

    private static readonly HashSet<string> KnownOthers = new(
        OtherCountries.Concat(OtherNames).Concat(UnitedStatesNames).Append(Other).Select(Key),
        StringComparer.OrdinalIgnoreCase);

    // Last on purpose: it reads OtherCountries, which must be filled first.
    private static readonly IReadOnlyList<string> PickList = BuildList();

    private static IReadOnlyList<string> BuildList()
    {
        var list = new List<string> { Canada, UnitedStates };
        list.AddRange(OtherCountries);
        list.Add(Other);
        return list;
    }
}
