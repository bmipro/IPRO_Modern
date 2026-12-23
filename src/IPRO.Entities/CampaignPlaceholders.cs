using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace IPRO.Entities;

// 764: what a campaign email can say about the person it goes to. A step's subject and body may hold these four
// placeholders; each is filled when the email is made, for that client. They are written the way an adviser would
// type them, in square brackets, any capitals, and survive the page editor (which may put a non-breaking space
// between the words).
//
//   [First name]      the client's first name. With none on file the placeholder goes, with the space before it:
//                     "Hello [First name]," reads "Hello,".
//   [Your name]       the adviser's first and last name.
//   [Your business]   the adviser's company name; the adviser's name when there is none.
//   [Date]            the day the client's date falls on, for a campaign that started from one ("March 14, 2027").
//                     For someone enrolled by hand there is no such date and it reads "coming up", so the library
//                     writes it as "... is [Date]".
public static class CampaignPlaceholders
{
    public const string FirstName = "[First name]";
    public const string YourName = "[Your name]";
    public const string YourBusiness = "[Your business]";
    public const string Date = "[Date]";
    public const string NoDateWords = "coming up";

    public static readonly IReadOnlyList<(string Token, string Meaning)> All = new[]
    {
        (FirstName, "the client's first name"),
        (YourName, "your name"),
        (YourBusiness, "your business name"),
        (Date, "the client's date, for a campaign that starts from one")
    };

    private const string Gap = @"(?:\s|&nbsp;|\u00A0)+";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    private static readonly Regex FirstNameToken = new(@"\[\s*first" + Gap + @"name\s*\]", Options, Limit);
    private static readonly Regex FirstNameTokenWithGapBefore = new(@"(?:\s|&nbsp;|\u00A0)*\[\s*first" + Gap + @"name\s*\]", Options, Limit);
    private static readonly Regex YourNameToken = new(@"\[\s*your" + Gap + @"name\s*\]", Options, Limit);
    private static readonly Regex YourBusinessToken = new(@"\[\s*your" + Gap + @"business\s*\]", Options, Limit);
    private static readonly Regex DateToken = new(@"\[\s*date\s*\]", Options, Limit);

    public static bool HasAny(string? text) =>
        !string.IsNullOrEmpty(text) && text.Contains('[') &&
        (FirstNameToken.IsMatch(text) || YourNameToken.IsMatch(text) || YourBusinessToken.IsMatch(text) || DateToken.IsMatch(text));

    public static string DateWords(DateTime? date) =>
        date is { } day ? day.ToString("MMMM d, yyyy", CultureInfo.GetCultureInfo("en-CA")) : NoDateWords;

    // html: the text is an email body, so each value is encoded before it goes in. A subject line is plain text.
    public static string Fill(string? text, string? clientFirstName, AgentUser? adviser, DateTime? eventDate, bool html)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('[')) return text ?? string.Empty;

        string Value(string? raw)
        {
            var value = (raw ?? string.Empty).Trim();
            return html ? WebUtility.HtmlEncode(value) : value;
        }

        var first = Value(clientFirstName);
        var yourName = Value($"{adviser?.FirstName} {adviser?.LastName}");
        var business = Value(adviser?.CompanyName);
        if (business.Length == 0) business = yourName;
        var date = Value(DateWords(eventDate));

        text = first.Length == 0
            ? FirstNameTokenWithGapBefore.Replace(text, string.Empty)
            : FirstNameToken.Replace(text, _ => first);
        text = YourNameToken.Replace(text, _ => yourName);
        text = YourBusinessToken.Replace(text, _ => business);
        text = DateToken.Replace(text, _ => date);
        return text;
    }
}
