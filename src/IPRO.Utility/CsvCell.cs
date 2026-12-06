using System.Text.RegularExpressions;

namespace IPRO.Utility;

// 678 (audit 2026-11-24 E-3): a cell a spreadsheet would read as a formula. A visitor's name, phone or message on a
// public form reaches the Website Leads, Clients and invoice exports; one starting with "=", "+", "-" or "@" (or a tab
// or a carriage return) ran as a formula when the adviser opened the file in Excel or Sheets, and HYPERLINK or
// IMPORTXML can send other rows out. Such a cell gets a leading apostrophe, which spreadsheets show as text. A plain
// number or phone number ("-50.00", "+1 416-555-0100") is left as it is: nothing runs, and the figures stay figures.
public static class CsvCell
{
    private static readonly Regex NumberLike = new(@"\A[+-]?[0-9][0-9 .,()/-]*\z", RegexOptions.CultureInvariant);

    public static string Neutralize(string? value)
    {
        value ??= string.Empty;
        if (value.Length == 0) return value;
        // 683 (audit 2026-11-26, DAT-5): Excel set to a ';' list separator (French Canada) splits a cell at each ';',
        // so "Pat;=HYPERLINK(...)" opened there as two cells, the second a formula. Each piece after a ';' gets the
        // same apostrophe a cell's start gets.
        if (value.Contains(';')) value = AfterSemicolons(value);
        var first = value[0];
        if (first is not ('=' or '+' or '-' or '@' or '\t' or '\r')) return value;
        return NumberLike.IsMatch(value) ? value : "'" + value;
    }

    private static bool IsTrigger(char c) => c is '=' or '+' or '-' or '@' or '\t' or '\r';

    // 683 (DAT-5): an apostrophe after each ';' whose piece would start a formula; a piece that is a plain number
    // ("10;-5") is left as it is, as a whole cell is.
    private static string AfterSemicolons(string value)
    {
        var text = new System.Text.StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            text.Append(value[i]);
            if (value[i] != ';' || i + 1 >= value.Length || !IsTrigger(value[i + 1])) continue;
            var end = value.IndexOf(';', i + 1);
            var piece = end < 0 ? value[(i + 1)..] : value[(i + 1)..end];
            if (!NumberLike.IsMatch(piece)) text.Append('\'');
        }
        return text.ToString();
    }

    // One CSV field: neutralized, then quoted when it holds a comma, a quote or a line break.
    public static string Escape(string? value)
    {
        var text = Neutralize(value);
        return text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    // Decision 38 (2026-12-06): one CSV field kept exactly as typed, only quoted when it holds a comma, a quote or a
    // line break. For the adviser's own invoice line descriptions in the Xero and QuickBooks exports only: "- Tax
    // return 2025" reached the accounting system as "'- Tax return 2025". Anything a client or a visitor can type
    // (names, emails, addresses) and every other export still goes through Escape.
    public static string QuoteOnly(string? value)
    {
        var text = value ?? string.Empty;
        return text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }
}
