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
    Task<ImportResult> ImportVCardAsync(Stream stream, int agentId);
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
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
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
        await csv.ReadAsync();
        csv.ReadHeader();

        while (await csv.ReadAsync())
        {
            try
            {
                var email = GetField(csv, "Email", "E-mail Address", "EmailAddress");
                if (string.IsNullOrWhiteSpace(email)) { skipped++; continue; }

                clients.Add(new Client
                {
                    AgentUserId  = agentId,
                    FirstName    = GetField(csv, "First Name", "FirstName", "Given Name") ?? "",
                    LastName     = GetField(csv, "Last Name", "LastName", "Surname") ?? "",
                    DateOfBirth  = TryParseDate(GetField(csv, "Date of Birth", "Birthdate", "Birthday", "DOB")),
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
                });
                imported++;
            }
            catch (Exception ex)
            {
                errors++;
                messages.Add($"Row {csv.CurrentIndex}: {ex.Message}");
                _logger.LogWarning(ex, "CSV import error at row {Row}", csv.CurrentIndex);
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

    // ── vCard Import ──────────────────────────────────────
    public async Task<ImportResult> ImportVCardAsync(Stream stream, int agentId)
    {
        var imported = 0; var skipped = 0; var errors = 0;
        var messages = new List<string>();

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var content = await reader.ReadToEndAsync();
        var cards   = content.Split("BEGIN:VCARD", StringSplitOptions.RemoveEmptyEntries);

        foreach (var card in cards)
        {
            try
            {
                var lines  = card.Split('\n').Select(l => l.Trim().TrimEnd('\r')).ToList();
                var email  = GetVCardField(lines, "EMAIL");
                if (string.IsNullOrWhiteSpace(email)) { skipped++; continue; }

                var fn     = GetVCardField(lines, "FN") ?? "";
                var n      = GetVCardField(lines, "N")?.Split(';') ?? Array.Empty<string>();
                var adr    = GetVCardField(lines, "ADR")?.Split(';') ?? Array.Empty<string>();

                imported++;
            }
            catch (Exception ex)
            {
                errors++;
                messages.Add($"vCard error: {ex.Message}");
            }
        }

        return new ImportResult(imported, skipped, errors, messages, new List<Client>());
    }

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

    private static DateTime? TryParseDate(string? value)
    {
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;
    }

    private static string? GetVCardField(List<string> lines, string property) =>
        lines.FirstOrDefault(l => l.StartsWith(property + ":", StringComparison.OrdinalIgnoreCase)
                               || l.StartsWith(property + ";", StringComparison.OrdinalIgnoreCase))
             ?.Split(':', 2).ElementAtOrDefault(1);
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
