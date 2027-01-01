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
    // 822 (decision 97): the Services page names every service, each with one sentence; every other Services
    // section (the Home page's) names the first few, names only.
    public const int HomeServices = 4, ServiceNameMax = 120, ServiceDetailMax = 160, ServicesRawMax = 4000;

    public sealed record Facts(string BusinessName, string City, string Province, FirstPagesAnswers Answers);
    public sealed record Block(int Id, int PageId, string PageTitle, string Type, string Heading, string Subheading, string Body, bool ServicesPage = false);

    public static bool Covers(WebsitePage page) =>
        page.IsHomePage || PageSlugs.Contains((page.Slug ?? "").Trim().ToLowerInvariant());

    public static List<Block> BlocksOf(IEnumerable<WebsitePage> pages) =>
        pages.Where(Covers).OrderBy(p => p.SortOrder)
            .SelectMany(p => p.Blocks.Where(b => b.IsVisible && BlockTypes.Contains(b.BlockType)).OrderBy(b => b.SortOrder)
                .Select(b => new Block(b.Id, p.Id, p.Title, b.BlockType, b.Heading ?? "", b.Subheading ?? "", b.Body ?? "",
                    string.Equals((p.Slug ?? "").Trim(), ServiceLines.ServicesSlug, StringComparison.OrdinalIgnoreCase))))
            .Take(MaxBlocks).ToList();

    public const string SystemPrompt =
        "You write the first website pages for a small Canadian business from facts its owner typed. You are given the facts, and the " +
        "blocks of the pages as JSON. Each block holds placeholder wording that would fit any business. WRITE NEW WORDING for each block " +
        "so that a visitor can tell at once what THIS business does, where, and for whom. Do not lightly edit the placeholder: it only " +
        "shows you what the block is for and about how long it should be. Plain, warm, confident language, Canadian spelling.\n" +
        "What each kind of block is for:\n" +
        "- Hero (the banner at the top of the Home page): the heading says what the business does and where, in ten words or fewer, " +
        "such as 'Plumbing for Barrie, Innisfil and Orillia'. The subheading is one sentence on who it serves and what sets it apart. " +
        "Leave its body empty.\n" +
        "- Services: heading and subheading name the line of work: write the subheading anew, one short line that says what " +
        "the business does for whom, and do not keep a placeholder such as 'Solutions designed around your needs'. The body is one service per line: exactly the services the owner " +
        "listed, in their words tidied up, nothing added. Every line names a service: a slogan or a promise ('On time, every time') " +
        "is not a service and never goes in this list. If the owner listed no services, return this block's body unchanged. " +
        "The lines already in a Services body are samples, not this business's services: when the owner listed services, no sample line " +
        "stays unless the owner listed that service, and every Services block names the same services in the same order, the ones a " +
        "customer asks for most first. A Services block marked \"detail\": \"full\" (the Services page) gives EVERY service the owner " +
        "listed, each line as the service's name, a colon and a space, then ONE plain sentence of at most twenty words on what that " +
        "service covers or when a customer needs it, such as 'Panel upgrades: Replacing an old panel or adding room for new circuits.' " +
        "The sentence describes the kind of work in general terms: no number, price, time, brand, promise, credential, or anything " +
        "about this business the owner did not give. A Services block without that mark gives the names only, one per line, no sentence.\n" +
        "- Text on the Home page: how working with this business goes, in terms of its line of work.\n" +
        "- Text on the About page: who the business is. Name the business. Say its line of work, the area it serves, who it serves, " +
        "how long it has been in business and what sets it apart, each ONLY if the owner gave it. ONE paragraph of three to five " +
        "sentences: the page shows a block's body as a single paragraph, so do not use line breaks. Write its subheading anew " +
        "as well: one short line from the owner's facts, such as the line of work and the area. Do not keep the placeholder's " +
        "subheading. A second Text block on the About page (what a customer can expect) is written anew too, in the terms of " +
        "this line of work: do not keep a placeholder sentence that fits another kind of business, such as one about " +
        "keeping information confidential for a trade that handles none.\n" +
        "- CallToAction and ContactForm: a short invitation to get in touch that fits the line of work. Write a CallToAction's " +
        "heading and subheading anew in the terms of this line of work (for an accountant, about their books or their taxes), " +
        "do not keep the placeholder, and leave its body empty.\n" +
        "Rules you must not break:\n" +
        "1. Use ONLY the facts given. Never invent or imply a number, a year, a count of customers, a price, opening hours, a response " +
        "time, a licence, a certification, a designation, an award, a membership, insurance or bonding, a guarantee, a ranking, a " +
        "testimonial, a result, a language spoken, a staff size, or a service, tool or method the owner did not list. If a fact was not " +
        "given, write around it; never fill the gap.\n" +
        "2. If years in business were given, state that number once, as 'N years in business' or 'for N years'. Write it as digits.\n" +
        "3. Do not call the business an expert, a specialist, the best, leading, trusted or experienced unless the owner used that word. " +
        "Do not compare it with other businesses.\n" +
        "Name the line of work in the owner's own words: do not add a professional title, a designation or a neighbouring field the " +
        "owner did not write (for an insurance advisor, do not write 'financial planning' or 'financial planner').\n" +
        "A designation or licence the owner wrote stays exactly as written and is not multiplied: if the owner wrote 'CPA', " +
        "write 'a CPA' or 'CPA', never 'CPAs' or 'our CPAs'; do not say how many people hold it, and do not attach it to the business ('a CPA firm') unless the owner did. " +
        "Name the area served in the owner's words: do not widen it to a region the owner did not write (three towns are not 'the Greater Toronto Area').\n" +
        "When you name the business, write its name exactly as given, every word of it: do not shorten it, and do not drop a word such as 'Test', 'Inc.' or 'Ltd.'.\n" +
        "4. Never give financial, tax, legal or medical advice, never promise an outcome, and never say what a customer will save or gain.\n" +
        "5. Plain text only: no HTML, no markdown, no emoji, no exclamation marks, no dashes used as punctuation. Write 'we' for the business.\n" +
        "6. Answer with a JSON array and nothing else, one object per block you were given, exactly: " +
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
            detail = b.Type == WebsiteBlockTypes.Services && b.ServicesPage ? "full" : null,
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
            var body = Plain(Text(item, "body"), block.Type == WebsiteBlockTypes.Services ? ServicesRawMax : BodyMax, oneLine: false);
            if (block.Type == WebsiteBlockTypes.Services)
                body = ServicesBody(OwnServices(body, block.Body, facts.Answers.Services), block, given);
            if (heading.Length == 0) continue;
            if (heading == block.Heading.Trim() && subheading == block.Subheading.Trim() && body == block.Body.Trim()) continue;
            if (ClaimNotGiven(heading + "\n" + subheading + "\n" + body, given, block) != null) continue;

            var page = proposed.FirstOrDefault(p => p.PageId == block.PageId);
            if (page == null) proposed.Add(page = new FirstPagesProposedPage { PageId = block.PageId, Title = block.PageTitle });
            page.Blocks.Add(new FirstPagesProposedBlock { BlockId = id, Heading = heading, Subheading = subheading, Body = body });
        }

        // One set of services on the whole website, told at two lengths (822, the owner's staging try: "the AI made the
        // home page and services the same"): the Services page's section names every one, each with its sentence;
        // every other Services section names the first few of that same list. A website without a Services page
        // keeps the fullest list everywhere, names only, as before.
        if (!string.IsNullOrWhiteSpace(facts.Answers.Services))
        {
            var lists = proposed.SelectMany(p => p.Blocks)
                .Where(b => byId[b.BlockId].Type == WebsiteBlockTypes.Services && b.Body.Length > 0).ToList();
            var full = lists.FirstOrDefault(b => byId[b.BlockId].ServicesPage);
            var source = full ?? lists.OrderByDescending(b => b.Body.Split('\n').Length).FirstOrDefault();
            if (source != null)
            {
                var names = source.Body.Split('\n').Select(ServiceLines.Name).Where(n => n.Length > 0).ToList();
                foreach (var list in lists.Where(l => l != full))
                    list.Body = string.Join("\n", full != null ? names.Take(HomeServices) : names);
            }
        }
        return proposed;
    }

    // Found on the owner's own staging try (2026-12-30, an electrician on the home-trades starter set): the starter's
    // sample services ("Repairs", "Maintenance and inspections") read like real ones, so the AI kept them beside the
    // owner's own. When the owner listed services, a line that is one of the block's sample lines stays only if the
    // owner's list says it in its own words; a list left empty by that is the owner's list as typed.
    internal static string OwnServices(string body, string sample, string? listed)
    {
        if (string.IsNullOrWhiteSpace(listed)) return body;
        var own = ServiceWords(listed).ToHashSet();
        var samples = (sample ?? "").Split('\n').Select(l => ServiceKey(ServiceLines.Name(l))).Where(k => k.Length > 0).ToHashSet();
        var lines = body.Split('\n')
            .Where(l => l.Length > 0 && (!samples.Contains(ServiceKey(ServiceLines.Name(l))) || ServiceWords(ServiceLines.Name(l)).All(own.Contains))).ToList();
        if (lines.Count == 0)
            lines = listed.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => Plain(l, 120, oneLine: true)).Where(l => l.Length > 0)
                .Select(l => char.ToUpperInvariant(l[0]) + l[1..]).ToList();
        return string.Join("\n", lines);
    }

    // A Services body as it is stored: one service per line. On the Services page a line keeps the sentence the AI
    // wrote after the name ("Name: sentence", ServiceLines), unless the sentence states something the owner did not
    // give (a number, a licence, a guarantee: ClaimNotGiven), in which case the name stands alone. Anywhere else a
    // line is the name alone. Sentences are let go from the last line up until the body fits.
    internal static string ServicesBody(string body, Block block, string givenLower)
    {
        var lines = new List<string>();
        foreach (var line in ServiceLines.Of(body))
        {
            var name = line.Name.Length > ServiceNameMax ? line.Name[..ServiceNameMax].TrimEnd() : line.Name;
            if (name.Length == 0) continue;
            var detail = block.ServicesPage && line.HasDetail && ClaimNotGiven(line.Detail, givenLower, block) == null ? line.Detail : "";
            if (detail.Length > ServiceDetailMax) detail = detail[..ServiceDetailMax].TrimEnd();
            lines.Add(detail.Length > 0 ? name + ": " + detail : name);
        }
        for (var i = lines.Count - 1; i >= 0 && string.Join("\n", lines).Length > BodyMax; i--) lines[i] = ServiceLines.Name(lines[i]);
        var text = string.Join("\n", lines);
        return text.Length > BodyMax ? text[..BodyMax].TrimEnd() : text;
    }

    private static readonly Regex NotLetters = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly HashSet<string> SmallWords = new() { "and", "the", "for", "our", "your", "with" };

    private static string ServiceKey(string line) => string.Join(" ", ServiceWords(line));

    // The words of a line that carry meaning, without a plural's last "s", so "Repairs" and "panel repair" meet.
    private static IEnumerable<string> ServiceWords(string text) =>
        NotLetters.Split((text ?? "").ToLowerInvariant())
            .Where(w => w.Length > 2 && !SmallWords.Contains(w))
            .Select(w => w.Length > 3 && w.EndsWith('s') ? w[..^1] : w);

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

    // Words that state a credential, a standing or a promise, in families: one is allowed only when the adviser used a
    // word of the same family themselves ("Licensed master plumber" allows "holds a master plumber licence") or the
    // block already said it. "Designation" is not in the list: found on a real draft (2026-12-20), "bringing a CPA
    // designation" lost an accountant's whole About page although CPA was the owner's own word; the word names a kind
    // of thing, and the designation itself (CPA, CFP) is a name this list could never hold.
    internal static readonly string[][] ClaimFamilies =
    {
        new[] { "licensed", "licence", "license" },
        new[] { "certified", "certification", "certificate" },
        new[] { "accredited", "accreditation" },
        new[] { "chartered" },
        new[] { "registered" },
        new[] { "award" },
        new[] { "insured", "insurance coverage", "liability insurance" },
        new[] { "bonded" },
        new[] { "guarantee", "guaranteed", "warranty" },
        new[] { "leading" },
        new[] { "top-rated", "top rated", "number one", "#1" },
        new[] { "trusted by" },
        new[] { "years of experience", "decades" },
        new[] { "since 19", "since 20" },
        new[] { "member of" },
    };

    private static readonly Regex Digits = new(@"\d+", RegexOptions.Compiled);

    private static string GivenText(Facts facts)
    {
        var a = facts.Answers;
        return string.Join("\n", facts.BusinessName, facts.City, facts.Province, a.Profession, a.Area, a.Services, a.WhoYouHelp, a.SetsYouApart,
            a.YearsInBusiness is > 0 ? a.YearsInBusiness.Value + " years in business, years of experience" : "").ToLowerInvariant();
    }

    // The first thing in the proposed text that the adviser did not give, or null when there is none.
    internal static string? ClaimNotGiven(string proposed, string givenLower, Block block)
    {
        var known = givenLower + "\n" + (block.Heading + "\n" + block.Subheading + "\n" + block.Body).ToLowerInvariant();
        var knownNumbers = Digits.Matches(known).Select(m => m.Value).ToHashSet();
        foreach (Match number in Digits.Matches(proposed))
            if (!knownNumbers.Contains(number.Value)) return number.Value;
        var lower = proposed.ToLowerInvariant();
        foreach (var family in ClaimFamilies)
        {
            if (family.Any(known.Contains)) continue;
            var word = family.FirstOrDefault(lower.Contains);
            if (word != null) return word;
        }
        return null;
    }
}
