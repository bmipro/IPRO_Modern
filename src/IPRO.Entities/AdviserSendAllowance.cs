using System;

namespace IPRO.Entities;

// 683 (audit 2026-11-26, W01-02 and W03-01): how many emails of one kind an adviser's account has been sent
// lately. One row per adviser and purpose (AdviserSendAllowances.TryTakeAsync claims a send with one
// statement). The limits that existed were per visitor, or counted rows a person could delete again, so
// someone else could fill an adviser's inbox and use up the platform's hourly email allowance.
public class AdviserSendAllowance
{
    public int AgentUserId { get; set; }
    public string Purpose { get; set; } = string.Empty;
    public DateTime WindowStartedAt { get; set; } = DateTime.UtcNow;
    public int SentInWindow { get; set; }
    public DateTime? LastSentAt { get; set; }
}
