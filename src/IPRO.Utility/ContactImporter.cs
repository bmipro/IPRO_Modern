using System.Globalization;
using System.Text;
using CsvHelper;
using CsvHelper.Configuration;
using IPRO.Entities;
using Microsoft.Extensions.Logging;

namespace IPRO.Utility;

public interface IContactImporter
{
    Task<ImportResult> ImportCsvAsync(Stream stream, int agentId);
    // 683 (audit 2026-11-26, U01-21): ImportVCardAsync is gone. Nothing called it, and it counted cards as
    // imported while returning none: a button wired to it would have said "N imported" and saved nothing.
    byte[] ExportToCsvAsync(IEnumerable<Client> clients);
}

public record ImportResult(int Imported, int Skipped, int Errors, List<string> Messages, List<Client> Clients);

public class ContactImporter : IContactImporter
{
    private readonly ILogger<ContactImporter> _logger;

    public ContactImporter(ILogger<ContactImporter> logger) => _logger = logger;

    // ── CSV Import ────────────────────────────────────────
    public async Task<ImportResult> ImportCsvAsync(Stream stream, int agentId)
    {
        var imported = 0; var skipped = 0; var errors = 0;
        var messages = new List<string>();
        var clients  = new List<Client>();

        // 683 (audit 2026-11-26, DAT-13): read in the encoding the file is in (ReadText), not as UTF-8 whatever it is.
        using var buffered = new MemoryStream();
        await stream.CopyToAsync(buffered);
        using var reader = new StringReader(ReadText(buffered.ToArray()));
        // 683 (audit 2026-11-26, U01-22): a cell CsvHelper cannot read (a stray quote mark) threw inside GetField,
        // which took it as "no such column": the row was skipped with no reason, or kept with that cell empty.
        // The cell is noted here instead, and the row is left out with its number in Messages.
        var badCell = false;
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            BadDataFound = _ => badCell = true,
            HasHeaderRecord = true,
            MissingFieldFound = null,
            HeaderValidated = null,
            TrimOptions = TrimOptions.Trim,
            // 683 (U01-04): a column is found whatever its capitals, spaces, dashes or underscores. Headers were
            // compared exactly, and iPro's own Clients export writes them without spaces (DateOfBirth, CellPhone,
            // UnitNumber...): ten columns of an export came back empty at the import, which said "Import complete".
            PrepareHeaderForMatch = args => HeaderKey(args.Header)
        };

        using var csv = new CsvReader(reader, config);
        // 683 (audit 2026-11-26, U01-22): an empty file has no header row; ReadHeader threw and the adviser saw the
        // error page.
        if (!await csv.ReadAsync())
        {
            messages.Add(EmptyFileMessage);
            return new ImportResult(0, 0, 0, messages, clients);
        }
        csv.ReadHeader();
        badCell = false;
        // 683 (audit 2026-11-26, W02-23): a file whose first row names no email column (another program's own
        // headings, or no heading row at all, so that the first contact is taken for the headings) had every row
        // skipped, and the adviser read "0 imported, 312 skipped" with no reason. It is said once, up front.
        if (!(csv.HeaderRecord ?? Array.Empty<string>()).Any(header => EmailHeaderKeys.Contains(HeaderKey(header))))
        {
            messages.Add(NoEmailColumnMessage);
            return new ImportResult(0, 0, 0, messages, clients);
        }

        while (await csv.ReadAsync())
        {
            try
            {
                var email = GetField(csv, EmailColumns);
                if (string.IsNullOrWhiteSpace(email)) { skipped++; continue; }

                var birthDate = GetField(csv, "Date of Birth", "Birthdate", "Birthday", "DOB");
                var dateOfBirth = ParseBirthDate(birthDate, out var ambiguousDate);
                var client = new Client
                {
                    AgentUserId  = agentId,
                    FirstName    = GetField(csv, "First Name", "FirstName", "Given Name") ?? "",
                    LastName     = GetField(csv, "Last Name", "LastName", "Surname") ?? "",
                    DateOfBirth  = dateOfBirth,
                    CompanyName  = GetField(csv, "Company", "Company Name", "Organization") ?? "",
                    Email        = email,
                    Email2       = GetField(csv, "Email 2", "E-mail Address 2", "EmailAddress2") ?? "",
                    Phone        = GetField(csv, "Phone", "Home Phone", "Home Number", "Home Phone 1") ?? "",
                    HomePhone2   = GetField(csv, "Home Phone 2", "Home Number 2") ?? "",
                    BusinessPhone = GetField(csv, "Business Phone", "Business Number", "Business Phone 1") ?? "",
                    BusinessPhone2 = GetField(csv, "Business Phone 2", "Business Number 2") ?? "",
                    CellPhone    = GetField(csv, "Mobile Phone", "Cell Phone", "Cell Number", "Cell Phone 1") ?? "",
                    CellPhone2   = GetField(csv, "Mobile Phone 2", "Cell Phone 2", "Cell Number 2") ?? "",
                    Fax          = GetField(csv, "Fax", "Fax Number", "Fax Phone", "Fax Number 1") ?? "",
                    Fax2         = GetField(csv, "Fax 2", "Fax Number 2") ?? "",
                    Address      = GetField(csv, "Address", "Business Street", "Home Street") ?? "",
                    UnitNumber   = GetField(csv, "Unit", "Unit Number", "Apt", "Suite") ?? "",
                    City         = GetField(csv, "City", "Business City", "Home City") ?? "",
                    // 683 (L01-03, the review of 2026-12-01): a row with no province whose country is "Ontario, Canada"
                    // keeps the province (ON) before the country becomes "Canada" below; those words were the only
                    // place that named it, and without it the tax would be the adviser's own province's. A province
                    // given in the file is never changed (ClientCountries.ProvinceFor).
                    Province     = ClientCountries.ProvinceFor(GetField(csv, "Province", "State", "Business State") ?? "", GetField(csv, "Country", "Business Country")),
                    PostalCode   = GetField(csv, "PostalCode", "Postal Code", "ZIP", "Business Postal Code") ?? "",
                    // 683 (audit 2026-11-26, L01-03): "CAN", "CDN", "canada." or "Ontario, Canada" in the file is
                    // stored as "Canada" (ClientCountries): the tax on this client's invoices reads the country,
                    // and those spellings used to switch it off. Any other value is kept as it is in the file.
                    Country      = ClientCountries.Normalize(GetField(csv, "Country", "Business Country") ?? "Canada"),
                    CreatedAt    = DateTime.UtcNow,
                    UpdatedAt    = DateTime.UtcNow
                };
                if (badCell)
                {
                    errors++;
                    messages.Add($"Row {csv.Parser.Row}: a cell has a quote mark in the wrong place, so this row was not imported. Correct the quote marks in that row and import it again.");
                    continue;
                }
                clients.Add(client);
                imported++;
                if (ambiguousDate)
                {
                    messages.Add($"Row {csv.Parser.Row}: the date of birth {birthDate!.Trim()} could be read day first or month first, so it was left blank. Write it year first (for example 1970-04-03) or add it on the client's page.");
                }
                // 683 (audit 2026-11-26, W02-24): a date of birth that is no date at all (31/02/1970, a spreadsheet's
                // day number, "unknown") was left blank with nothing said. The row is named, as the unclear ones are.
                else if (dateOfBirth == null && !IsBlankBirthDate(birthDate))
                {
                    messages.Add($"Row {csv.Parser.Row}: the date of birth {BirthDateAsTyped(birthDate)} could not be read as a date, so it was left blank. Write it year first (for example 1970-04-03) or add it on the client's page.");
                }
            }
            catch (Exception ex)
            {
                // 683 (audit 2026-11-26, U01-22): the row's number in the file (CurrentIndex was a column number).
                errors++;
                messages.Add($"Row {csv.Parser.Row}: {ex.Message}");
                _logger.LogWarning(ex, "CSV import error at row {Row}", csv.Parser.Row);
            }
            finally
            {
                badCell = false;
            }
        }

        return new ImportResult(imported, skipped, errors, messages, clients);
    }

    // 683 (audit 2026-11-26, DAT-13): the text of an uploaded file, in the encoding it was saved in. Excel's plain
    // "CSV (Comma delimited)" on Windows writes the older Windows encoding (1252), where an accented letter is one
    // byte; read as UTF-8, every such letter came out as the replacement mark and a name with accents was stored damaged,
    // with nothing said. A byte-order mark decides (UTF-8, UTF-16 either way). Without one the bytes are UTF-8 when
    // they are valid UTF-8 (plain English is), and Windows-1252 when they are not. A UTF-8 file with a damaged
    // letter or two stays UTF-8: it has more whole accented letters than broken ones, which a 1252 file never has.
    public static string ReadText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            var lenient = Encoding.UTF8.GetString(bytes);
            var broken = lenient.Count(c => c == Replacement);
            var whole = lenient.Count(c => c > 0x7F && c != Replacement);
            return whole > broken ? lenient : Windows1252.GetString(bytes);
        }
    }

    private const char Replacement = (char)0xFFFD;   // what a decoder writes for bytes it cannot read
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    // ── CSV Export ────────────────────────────────────────
    public byte[] ExportToCsvAsync(IEnumerable<Client> clients)
    {
        using var ms     = new MemoryStream();
        using var writer = new StreamWriter(ms, Encoding.UTF8);
        using var csv    = new CsvWriter(writer, CultureInfo.InvariantCulture);

        csv.WriteHeader<ClientCsvRecord>();
        csv.NextRecord();
        foreach (var c in clients)
        {
            // 678 (audit E-3): every text cell neutralized, so a visitor's "=HYPERLINK(...)" stays text in a spreadsheet.
            csv.WriteRecord(new ClientCsvRecord
            {
                FirstName    = CsvCell.Neutralize(c.FirstName),
                LastName     = CsvCell.Neutralize(c.LastName),
                DateOfBirth  = CsvCell.Neutralize(c.DateOfBirth?.ToString("yyyy-MM-dd") ?? ""),
                CompanyName  = CsvCell.Neutralize(c.CompanyName),
                Email        = CsvCell.Neutralize(c.Email),
                Email2       = CsvCell.Neutralize(c.Email2),
                Phone        = CsvCell.Neutralize(c.Phone),
                HomePhone2   = CsvCell.Neutralize(c.HomePhone2),
                BusinessPhone = CsvCell.Neutralize(c.BusinessPhone),
                BusinessPhone2 = CsvCell.Neutralize(c.BusinessPhone2),
                CellPhone    = CsvCell.Neutralize(c.CellPhone),
                CellPhone2   = CsvCell.Neutralize(c.CellPhone2),
                Fax          = CsvCell.Neutralize(c.Fax),
                Fax2         = CsvCell.Neutralize(c.Fax2),
                Address      = CsvCell.Neutralize(c.Address),
                UnitNumber   = CsvCell.Neutralize(c.UnitNumber),
                City         = CsvCell.Neutralize(c.City),
                Province     = CsvCell.Neutralize(c.Province),
                PostalCode   = CsvCell.Neutralize(c.PostalCode),
                Country      = CsvCell.Neutralize(c.Country),
                // Effective consent, not the newsletter flag alone. This column travels into
                // whatever tool the agent imports the CSV into, and a globally opted-out client
                // exported as Subscribed=true becomes a CASL problem somewhere this code cannot see.
                Subscribed   = c.IsNewsletterSubscribed && c.EmailOptOutAt == null
            });
            csv.NextRecord();
        }
        writer.Flush();
        return ms.ToArray();
    }

    // 683 (U01-04): "Date of Birth", "DateOfBirth", "date_of_birth" and "DATE-OF-BIRTH" are one column.
    public static string HeaderKey(string? header)
    {
        var key = new StringBuilder();
        foreach (var ch in header ?? string.Empty)
        {
            if (char.IsWhiteSpace(ch) || ch == '_' || ch == '-') continue;
            key.Append(char.ToLowerInvariant(ch));
        }
        return key.ToString();
    }

    private static string? GetField(CsvReader csv, params string[] fieldNames)
    {
        foreach (var name in fieldNames)
        {
            try { var val = csv.GetField<string>(name); if (!string.IsNullOrWhiteSpace(val)) return val; }
            catch { /* field not found, try next */ }
        }
        return null;
    }

    public const string EmptyFileMessage = "The file is empty: it has no heading row, so nothing was imported.";

    // 683 (audit 2026-11-26, W02-23): the headings an email address is read from, and what the adviser is told when
    // the first row has none of them.
    private static readonly string[] EmailColumns = { "Email", "E-mail Address", "EmailAddress" };
    private static readonly HashSet<string> EmailHeaderKeys = EmailColumns.Select(HeaderKey).ToHashSet();
    public const string NoEmailColumnMessage = "Nothing was imported: the first row of the file must name its columns, and none of them is Email. Add a heading row (for example First Name, Last Name, Email), or rename the column that holds the email addresses to Email, and import the file again.";

    // 683 (audit 2026-11-26, W02-24): no date was given. Outlook writes 0/0/00 for an empty birthday.
    public static bool IsBlankBirthDate(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.All(ch => ch == '0' || ch == '/' || ch == '-' || ch == '.' || char.IsWhiteSpace(ch));

    // The cell as the file has it, kept short for the result message.
    private static string BirthDateAsTyped(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length > 30 ? text[..30] + "..." : text;
    }

    // 683 (audit 2026-11-26, U01-22): a date of birth as the file has it. DateTime.TryParse read every date month
    // first, so 03/04/1970 typed day first became 4 March. Now a year-first date (1970-04-03, as iPro's export
    // writes it) is read as it is; day and month in either order are read only when the order is plain (a number
    // above 12, or both the same); otherwise the date is left blank and `ambiguous` says so. A date with the
    // month in words (3 April 1970) is read as before.
    public static DateTime? ParseBirthDate(string? value, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var cut = text.IndexOfAny(new[] { ' ', 'T' });
        var parts = (cut > 0 ? text[..cut] : text).Split(new[] { '-', '/', '.' });
        if (parts.Length == 3 && parts.All(part => part.Length is > 0 and <= 4 && part.All(char.IsAsciiDigit)))
        {
            var first = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var second = int.Parse(parts[1], CultureInfo.InvariantCulture);
            var third = int.Parse(parts[2], CultureInfo.InvariantCulture);
            if (parts[0].Length == 4) return DateOrNull(first, second, third);
            if (parts[2].Length != 4 && parts[2].Length != 2) return null;
            var year = parts[2].Length == 2 ? CultureInfo.InvariantCulture.Calendar.ToFourDigitYear(third) : third;
            if (first > 12 && second <= 12) return DateOrNull(year, second, first);
            if (second > 12 && first <= 12) return DateOrNull(year, first, second);
            if (first == second) return DateOrNull(year, first, second);
            if (first is >= 1 and <= 12 && second is >= 1 and <= 12) ambiguous = true;
            return null;
        }
        return text.Any(char.IsLetter) && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var named)
            ? named.Date
            : null;
    }

    private static DateTime? DateOrNull(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateTime(year, month, day)
            : null;
}

public class ClientCsvRecord
{
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string DateOfBirth { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string Email { get; set; } = "";
    public string Email2 { get; set; } = "";
    public string Phone { get; set; } = "";
    public string HomePhone2 { get; set; } = "";
    public string BusinessPhone { get; set; } = "";
    public string BusinessPhone2 { get; set; } = "";
    public string CellPhone { get; set; } = "";
    public string CellPhone2 { get; set; } = "";
    public string Fax { get; set; } = "";
    public string Fax2 { get; set; } = "";
    public string Address { get; set; } = "";
    public string UnitNumber { get; set; } = "";
    public string City { get; set; } = "";
    public string Province { get; set; } = "";
    public string PostalCode { get; set; } = "";
    public string Country { get; set; } = "";
    public bool Subscribed { get; set; }
}
