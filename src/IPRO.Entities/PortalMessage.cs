namespace IPRO.Entities;

public class PortalMessage
{
    // 683 (audit 2026-11-26, W03-02): the column is longtext and nothing bounded what was posted into it (the
    // form limit is about 4 MB a message) or how often. A message is a few paragraphs; a document is an upload.
    public const int MaxBodyLength = 5000;
    // What one client may send in an hour. A conversation is far below it; a script is stopped by it.
    public const int MaxFromClientPerHour = 30;

    // The body as stored (line ends as the browser counts them, so the text box's own limit and this agree),
    // or null when it is longer than MaxBodyLength.
    public static string? Fit(string? body)
    {
        var text = (body ?? string.Empty).Replace("\r\n", "\n").Trim();
        return text.Length > MaxBodyLength ? null : text;
    }

    public int Id { get; set; }
    public int ClientId { get; set; }
    public bool IsFromClient { get; set; }
    public string AuthorName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public bool IsReadByAgent { get; set; }
    public bool IsReadByClient { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public Client Client { get; set; } = null!;
}
