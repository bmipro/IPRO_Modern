namespace IPRO.Business.Interfaces;

// 683 (audit 2026-11-26, DAT-4): why a call gave nothing to use. Every failed draft was given back to the account's
// day, the ones Anthropic ran and billed included, so the daily number did not cap what an account could cost.
// AiDraftAllowance.FailedAsync decides with this what a failed draft costs the account.
public enum AiFailure
{
    // Something usable came back (or the caller is a stand-in that does not say).
    None,
    // The request never ran: no key, no connection, or Anthropic answered with an error instead of running it
    // (overloaded, unavailable, refused). Nothing is charged for it.
    NotRun,
    // The request reached Anthropic and may have been billed: iPro's wait ran out, or the answer could not be read.
    MayBeBilled
}

public record AiActionReasonResult(string? Reason, int InputTokens, int OutputTokens)
{
    public static readonly AiActionReasonResult Empty = new(null, 0, 0);
    public AiFailure Failure { get; init; } = AiFailure.None;
}

public record AiNewsletterDraftResult(string? Subject, string? BodyHtml, int InputTokens, int OutputTokens)
{
    public static readonly AiNewsletterDraftResult Empty = new(null, null, 0, 0);
    public AiFailure Failure { get; init; } = AiFailure.None;
}

// A blog post draft: title, a one-or-two-sentence summary for listings, and the body HTML. Same
// contract as the newsletter draft -- a null Title means the model ignored the format and the
// whole text is in BodyHtml for the agent to salvage by hand.
public record AiBlogPostDraftResult(string? Title, string? Summary, string? BodyHtml, int InputTokens, int OutputTokens)
{
    public static readonly AiBlogPostDraftResult Empty = new(null, null, null, 0, 0);
    public AiFailure Failure { get; init; } = AiFailure.None;
}

public interface IAiSuggestionService
{
    Task<AiActionReasonResult> GenerateActionReasonAsync(string situation, CancellationToken cancellationToken = default);
    Task<AiActionReasonResult> DraftSocialPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default);
    Task<AiNewsletterDraftResult> DraftNewsletterAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default);
    Task<AiBlogPostDraftResult> DraftBlogPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default);
    // 730: the first website pages. The caller builds both texts (FirstPagesWriter) and reads the answer; Reason is the raw answer.
    // A stand-in that does not write pages answers that it never ran.
    Task<AiActionReasonResult> DraftFirstPagesAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
        Task.FromResult(AiActionReasonResult.Empty with { Failure = AiFailure.NotRun });
}
