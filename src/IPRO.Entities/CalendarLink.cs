namespace IPRO.Entities;

// 774: the private address an adviser's phone or computer subscribes to (iPhone, Mac, Outlook). One for each adviser.
public class CalendarLink
{
    public int AgentUserId { get; set; }
    public string LinkKey { get; set; } = string.Empty;   // the address carries it sealed (CalendarLinks); a new one ends the old address
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastReadAt { get; set; }             // when a calendar last looked
}
