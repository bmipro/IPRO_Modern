using System;

namespace IPRO.Entities;

// 683 (audit 2026-11-26, W01-03; the owner's decision of 2026-11-29): a welcome email that is owed. A sign-up
// without a trial invitation used to be welcomed by email at once, before anything showed the address was the
// person's own: a script could send strangers a welcome carrying whatever it typed as the name. The row is
// written at sign-up and taken when the account's subscription starts (SignupWelcome): one row, one email.
public class PendingSignupWelcome
{
    public int AgentUserId { get; set; }
    public DateTime QueuedAt { get; set; } = DateTime.UtcNow;
}
