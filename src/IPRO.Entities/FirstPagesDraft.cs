using System;
using System.Collections.Generic;
using System.Text.Json;

namespace IPRO.Entities;

// 730 (decision 74, 2026-12-20): the first website pages the AI drafts from a new adviser's own answers. One row an
// account. The proposed text is HELD here, beside the pages: a page on the site changes only when the adviser presses
// "Use this" for it. The answers are kept so the adviser can see what the draft was written from.
public class FirstPagesDraft
{
    public int Id { get; set; }
    public int AgentUserId { get; set; }
    public string Status { get; set; } = FirstPagesStatus.Writing;
    public string AnswersJson { get; set; } = "{}";
    public string ProposalJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public FirstPagesAnswers Answers()
    {
        try { return JsonSerializer.Deserialize<FirstPagesAnswers>(AnswersJson, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public List<FirstPagesProposedPage> Proposal()
    {
        try { return JsonSerializer.Deserialize<List<FirstPagesProposedPage>>(ProposalJson, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public void Set(FirstPagesAnswers answers) => AnswersJson = JsonSerializer.Serialize(answers);
    public void Set(List<FirstPagesProposedPage> proposal) => ProposalJson = JsonSerializer.Serialize(proposal);
}

public static class FirstPagesStatus
{
    public const string Writing = "Writing";   // answers saved, the AI has not answered yet
    public const string Ready = "Ready";       // proposed text waits for the adviser
    public const string Failed = "Failed";     // the AI did not give usable text; the adviser keeps the starter pages
    public const string Skipped = "Skipped";   // the adviser chose not to answer
    public const string Done = "Done";         // every proposed page was used or kept
    public const string Asking = "Asking";     // the adviser chose Start again: the questions show, with the earlier answers
    public const int MaxLength = 20;
}

// 810 (decision 84, the owner 2026-12-28): the guided set-up's three steps. Look = the business questions are
// answered and the look is next; Pages = the look is chosen and the pages are next; Done = finished.
public static class SetupSteps
{
    public const string Look = "look", Pages = "pages", Done = "done";
    // 810: the set-up is finished and the adviser hid the Dashboard's Finish card.
    public const string Closed = "closed";
    public const int Count = 3;
}

// What the adviser typed. Every field is optional; only these, the business name and the profession reach the AI.
public class FirstPagesAnswers
{
    public const int ServicesMax = 600, AreaMax = 160, TextMax = 400, YearsMax = 150;
    public string Profession { get; set; } = string.Empty;
    public string Services { get; set; } = string.Empty;
    public string Area { get; set; } = string.Empty;
    public int? YearsInBusiness { get; set; }
    public string WhoYouHelp { get; set; } = string.Empty;
    public string SetsYouApart { get; set; } = string.Empty;
    // 810 (decision 84): where the guided set-up stands, "" when the account never used it. Not an answer: the
    // writer reads the named fields above and nothing else.
    public string Setup { get; set; } = string.Empty;
    // 815 (decision 88): the finish list's "Pages you may not need" was answered with Keep them all. Not an answer
    // either: it only stops the line from asking again.
    public bool ExtrasKept { get; set; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Services) && string.IsNullOrWhiteSpace(Area) && YearsInBusiness == null
        && string.IsNullOrWhiteSpace(WhoYouHelp) && string.IsNullOrWhiteSpace(SetsYouApart);
}

public class FirstPagesProposedPage
{
    public int PageId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Decision { get; set; } = string.Empty;   // "", Used, Kept
    // 811: when the page was read for this wording (UTC), set by the job that wrote it. A section of the page saved
    // after this was changed by hand since, and the review warns before Use this replaces it. Null on a proposal
    // written before 811: nothing is known, and it behaves as it did.
    public DateTime? WrittenAt { get; set; }
    public List<FirstPagesProposedBlock> Blocks { get; set; } = new();

    public const string Used = "Used", Kept = "Kept";
}

public class FirstPagesProposedBlock
{
    public int BlockId { get; set; }
    // 811: what the section said when the pages were read for writing, as one short value (Wording). The review
    // compares it with what the section says now, so only a change of WORDS counts as "changed by hand": the page
    // editor stamps a section's time for a new picture too. "" in a proposal written before this was kept.
    public string Was { get; set; } = string.Empty;

    public static string Wording(string? heading, string? subheading, string? body)
    {
        var text = (heading ?? string.Empty).Trim() + (char)0x1F + (subheading ?? string.Empty).Trim() + (char)0x1F + (body ?? string.Empty).Replace("\r", string.Empty).Trim();
        return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }
    public string Heading { get; set; } = string.Empty;
    public string Subheading { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
}
