using IPRO.Entities;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W07-29), the owner's decision 34 (2026-12-05): since W07-29 a website form no longer writes a
// visitor's phone or names into a client found by their email (anyone who knows a client's email could type them);
// the lead keeps them. The adviser copies them with one button on the lead once they know they are right. This is
// what that button would change: the lead's phone, first name and last name, each only when the lead has one and it
// is not what the client's record already says. A blank on the lead never blanks the record.
public static class WebsiteLeadCopy
{
    public const string ButtonText = "Copy phone and name to this client";

    public sealed record Change(string Field, string From, string To);

    // A record changed after the lead arrived may hold the adviser's own correction (a new phone): an older lead must not
    // offer to put the old one back. Ten minutes covers the form's own save of the contact when the lead came in.
    public static readonly TimeSpan RecordChangedAfterLead = TimeSpan.FromMinutes(10);

    public static bool RecordChangedSince(WebsiteLead lead, Client client) => client.UpdatedAt > lead.CreatedAt + RecordChangedAfterLead;

    // What the button would change; empty (no button) when nothing differs or the record changed after the lead.
    public static List<Change> Changes(WebsiteLead lead, Client client) =>
        RecordChangedSince(lead, client) ? new List<Change>() : Differences(lead, client);

    public static List<Change> Differences(WebsiteLead lead, Client client)
    {
        var changes = new List<Change>();
        Add(changes, "first name", client.FirstName, lead.FirstName, 80);   // the client columns' sizes (IPRODbContext)
        Add(changes, "last name", client.LastName, lead.LastName, 80);
        Add(changes, "phone", client.Phone, lead.Phone, 40);
        return changes;
    }

    public static void Apply(Client client, IEnumerable<Change> changes)
    {
        foreach (var change in changes)
        {
            switch (change.Field)
            {
                case "first name": client.FirstName = change.To; break;
                case "last name": client.LastName = change.To; break;
                case "phone": client.Phone = change.To; break;
            }
        }
    }

    // "phone (blank) becomes 416-555-0199; first name Dee becomes Dana"
    public static string Describe(IEnumerable<Change> changes) =>
        string.Join("; ", changes.Select(c => $"{c.Field} {(c.From.Trim().Length == 0 ? "(blank)" : c.From.Trim())} becomes {c.To}"));

    private static void Add(List<Change> changes, string field, string? current, string? typed, int max)
    {
        var to = (typed ?? string.Empty).Trim();
        if (to.Length == 0) return;
        if (to.Length > max) to = to[..max].TrimEnd();
        var from = current ?? string.Empty;
        if (string.Equals(from.Trim(), to, StringComparison.Ordinal)) return;
        changes.Add(new Change(field, from, to));
    }
}
