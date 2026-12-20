using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPRO.Entities;

namespace IPRO.Business.Services;

// 730 (decision 74, 2026-12-20): what is sent to the AI for a new adviser's first pages, and what is kept of its
// answer. Nothing here calls the AI or the database, so every rule can be tested as it stands.
//
// The rules the owner set: the AI writes ONLY the wording (heading, line under it, body) of blocks the page already
// has; layout, pictures, buttons, forms and anything it was not shown stay as they are. It is given only what the
// adviser typed, the business name, the city and the profession. A block whose proposed text holds a number, or a
// claim word (licensed, certified, award, guarantee ...), that the adviser did not give is NOT kept: the page keeps
// its present text for that block.
public static class FirstPagesWriter
{
    // The pages a draft covers, by address, and the kinds of block whose wording may be proposed.
    public static readonly string[] PageSlugs = { "home", "about", "services", "contact" };
    public static readonly string[] BlockTypes =
    {
        WebsiteBlockTypes.Hero, WebsiteBlockTypes.Text, WebsiteBlockTypes.Services, WebsiteBlockTypes.CallToAction, WebsiteBlockTypes.ContactForm,
    };

    public const int HeadingMax = 120, SubheadingMax = 220, BodyMax = 1500, MaxBlocks = 24;

    public sealed record Facts(string BusinessName, string City, string Province, FirstPagesAnswers Answers);
    public sealed record Block(int Id, int PageId, string PageTitle, string Type, string Heading, string Subheading, string Body);

    public static bool Covers(WebsitePage page) =>
        page.IsHomePage || PageSlugs.Contains((page.Slug ?? "").Trim().ToLowerInvariant());

    public static List<Block> BlocksOf(IEnumerable<WebsitePage> pages) =>
        pages.Where(Covers).OrderBy(p => p.SortOrder)
            .SelectMany(p => p.Blocks.Where(b => b.IsVisible && BlockTypes.Contains(b.BlockType)).OrderBy(b => b.SortOrder)
                .Select(b => new Block(b.Id, p.Id, p.Title, b.BlockType, b.Heading ?? "", b.Subheading ?? "", b.Body ?? "")))
            .Take(MaxBlocks).ToList();

    public const string SystemPrompt =
        "You write the first website pages for a small business from facts its owner typed. " +
        "You are given the facts and the blocks of the pages as JSON. Rewrite the heading, subheading and body of each block so the page " +
        "is about THIS business, in plain, warm, confident language a customer would read. Rules you must not break:\n" +
        "1. Use ONLY the facts given. Never invent or imply a number, a year, a count of customers, a price, a licence, a certification, " +
        "a designation, an award, a membership, insurance or bonding, a guarantee, a ranking, a testimonial or a result. If a fact is not " +
        "given, leave the subject out.\n" +
        "2. Never give financial, tax, legal or medical advice, and never promise an outcome.\n" +
        "3. Keep each block's purpose and rough length. A block of type Services has a body of one service per line: write one line per " +
        "service the owner listed, in their words tidied up, and nothing they did not list. If they listed no services, return that block unchanged.\n" +
        "4. Plain text only: no HTML, no markdown, no emoji. Write 'we' for the business.\n" +
        "5. Answer with a JSON array and nothing else, one object per block you were given, exactly: " +
        "[{\"id\": <the block's id>, \"heading\": \"...\", \"subheading\": \"...\", \"body\": \"...\"}]";

    public static string UserMessage(Facts facts, IReadOnlyList<Block> blocks)
    {
        var a = facts.Answers;
        var text = new StringBuilder();
        text.AppendLine("FACTS (everything the owner gave; a line that is missing was not given):");
        Line(text, "Business name", facts.BusinessName);
        Line(text, "Line of work", a.Profession);
        Line(text, "Based in", string.Join(", ", new[] { facts.City, facts.Province }.Where(v => !string.IsNullOrWhiteSpace(v))));
        Line(text, "Area served", a.Area);
        Line(text, "Services offered", a.Services);
        if (a.YearsInBusiness is > 0) Line(text, "Years in business", a.YearsInBusiness.Value.ToString());
        Line(text, "Who they serve", a.WhoYouHelp);
        Line(text, "What sets them apart, in the owner's words", a.SetsYouApart);
        text.AppendLine();
        text.AppendLine("BLOCKS:");
        text.Append(JsonSerializer.Serialize(blocks.Select(b => new
        {
            id = b.Id, page = b.PageTitle, type = b.Type, heading = b.Heading, subheading = b.Subheading, body = b.Body,
        })));
        return text.ToString();
    }

    private static void Line(StringBuilder text, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) text.Append(label).Append(": ").AppendLine(value.Trim());
    }

    // What is kept of the AI's answer: only blocks it was shown, as plain text within the lengths, that pass the facts
    // check and differ from what the page has. An answer that cannot be read gives nothing.
    public static List<FirstPagesProposedPage> Keep(string? answer, Facts facts, IReadOnlyList<Block> blocks)
    {
        var proposed = new List<FirstPagesProposedPage>();
        if (string.IsNullOrWhiteSpace(answer)) return proposed;
        var start = answer.IndexOf('['); var end = answer.LastIndexOf(']');
        if (start < 0 || end <= start) return proposed;
        JsonElement array;
        try { array = JsonSerializer.Deserialize<JsonElement>(answer[start..(end + 1)]); }
        catch (JsonException) { return proposed; }
        if (array.ValueKind != JsonValueKind.Array) return proposed;

        var given = GivenText(facts);
        var byId = blocks.ToDictionary(b => b.Id);
        var seen = new HashSet<int>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idValue) || !idValue.TryGetInt32(out var id)) continue;
            if (!byId.TryGetValue(id, out var block) || !seen.Add(id)) continue;
            var heading = Plain(Text(item, "heading"), HeadingMax, oneLine: true);
            var subheading = Plain(Text(item, "subheading"), SubheadingMax, oneLine: true);
            var body = Plain(Text(item, "body"), BodyMax, oneLine: false);
            if (heading.Length == 0) continue;
            if (heading == block.Heading.Trim() && subheading == block.Subheading.Trim() && body == block.Body.Trim()) continue;
            if (ClaimNotGiven(heading + "\n" + subheading + "\n" + body, given, block) != null) continue;

            var page = proposed.FirstOrDefault(p => p.PageId == block.PageId);
            if (page == null) proposed.Add(page = new FirstPagesProposedPage { PageId = block.PageId, Title = block.PageTitle });
            page.Blocks.Add(new FirstPagesProposedBlock { BlockId = id, Heading = heading, Subheading = subheading, Body = body });
        }
        return proposed;
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static readonly Regex Tags = new("<[^>]{0,200}>", RegexOptions.Compiled);

    internal static string Plain(string text, int max, bool oneLine)
    {
        text = Tags.Replace(text ?? "", " ").Replace("<", "").Replace(">", "").Replace("\r", "");
        text = new string(text.Where(c => c == '\n' || !char.IsControl(c)).ToArray());
        var lines = text.Split('\n').Select(l => string.Join(" ", l.Split(' ', StringSplitOptions.RemoveEmptyEntries))).Where(l => l.Length > 0);
        text = string.Join(oneLine ? " " : "\n", lines);
        return text.Length > max ? text[..max].TrimEnd() : text;
    }

    // Words that state a credential, a standing or a promise. One is allowed only when the adviser used it themselves
    // or the block already said it.
    internal static readonly string[] ClaimWords =
    {
        "licensed", "licence", "license", "certified", "certification", "accredited", "designation", "chartered", "registered",
        "award", "insured", "bonded", "guarantee", "guaranteed", "warranty", "leading", "top-rated", "top rated", "number one",
        "#1", "trusted by", "years of experience", "decades", "since 19", "since 20", "member of",
    };

    private static readonly Regex Digits = new(@"\d+", RegexOptions.Compiled);

    private static string GivenText(Facts facts)
    {
        var a = facts.Answers;
        return string.Join("\n", facts.BusinessName, facts.City, facts.Province, a.Profession, a.Area, a.Services, a.WhoYouHelp, a.SetsYouApart,
            a.YearsInBusiness is > 0 ? a.YearsInBusiness.Value.ToString() : "").ToLowerInvariant();
    }

    // The first thing in the proposed text that the adviser did not give, or null when there is none.
    internal static string? ClaimNotGiven(string proposed, string givenLower, Block block)
    {
        var known = givenLower + "\n" + (block.Heading + "\n" + block.Subheading + "\n" + block.Body).ToLowerInvariant();
        var knownNumbers = Digits.Matches(known).Select(m => m.Value).ToHashSet();
        foreach (Match number in Digits.Matches(proposed))
            if (!knownNumbers.Contains(number.Value)) return number.Value;
        var lower = proposed.ToLowerInvariant();
        foreach (var word in ClaimWords)
            if (lower.Contains(word) && !known.Contains(word)) return word;
        return null;
    }
}
