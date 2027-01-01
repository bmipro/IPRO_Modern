using System.Net.Http.Json;
using System.Text.Json;
using IPRO.Business.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPRO.Business.Services;

public class AnthropicAiSuggestionService : IAiSuggestionService
{
    private const string Model = "claude-haiku-4-5-20251001";
    private const string SystemPrompt =
        "You write a single short sentence (under 20 words) for a financial advisor's CRM dashboard, " +
        "explaining why a suggested action matters right now. Be specific to the situation given, not generic. " +
        "Do not restate names or repeat the action itself — add the underlying reasoning. " +
        "No preamble, no quotation marks, just the sentence.";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    // 730: four pages of wording take longer than one sentence or one article; it runs in a background job, never in a request.
    private static readonly HttpClient LongHttp = new() { Timeout = TimeSpan.FromSeconds(90) };
    public const int FirstPagesMaxTokens = 4000;
    // 822: a model that thinks before it answers (every current one but Haiku 4.5) spends part of max_tokens on
    // that thinking, so its ceiling leaves room for both; and it takes an effort level, which Haiku 4.5 refuses.
    public const int FirstPagesThinkingMaxTokens = 16000;
    public static bool ThinksByDefault(string model) => !model.StartsWith("claude-haiku-4-5", StringComparison.OrdinalIgnoreCase);
    // Decision 98 (2027-01-01, after the owner read its drafts on the work PC): Claude Sonnet 5.6 writes a website's
    // first pages. The setting Ai:FirstPagesModel still names another model without a release.
    public const string FirstPagesDefaultModel = "claude-sonnet-5-6";
    public static string FirstPagesModelOf(AiSettings settings) =>
        string.IsNullOrWhiteSpace(settings.FirstPagesModel) ? FirstPagesDefaultModel : settings.FirstPagesModel.Trim();
    // A request a safety classifier declines comes back as an ordinary answer with stop_reason "refusal". The
    // models that can decline this way take "fallbacks": "default" (beta server-side-fallback-2026-07-01), which
    // has Anthropic run the same request again on its recommended substitute inside the same call. The Haiku
    // models take no such parameter.
    public const string FallbackBeta = "server-side-fallback-2026-07-01";
    public static bool TakesFallbacks(string model) =>
        model.StartsWith("claude-sonnet-5-5", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-sonnet-5-6", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-opus-5", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-fable-5", StringComparison.OrdinalIgnoreCase);

    private readonly AiSettings _settings;
    private readonly ILogger<AnthropicAiSuggestionService> _logger;

    public AnthropicAiSuggestionService(IOptions<AiSettings> settings, ILogger<AnthropicAiSuggestionService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    // 626: who the draft is written for, by the adviser's business type (BusinessWords).
    private static string Writer(string? businessType) => IPRO.Entities.BusinessWords.For(businessType).AiWriter;

    private static string SocialPostSystemPrompt(string? businessType) =>
        $"You draft a single social media post for {Writer(businessType)}'s business page. " +
        "Keep it under 280 characters so it works everywhere, professional but warm in tone, no more than one emoji, " +
        "no hashtag spam (at most 2 relevant hashtags), no financial promises or guarantees. " +
        "No preamble, no quotation marks, just the post text.";

    private static string NewsletterSystemPrompt(string? businessType) =>
        $"You draft a newsletter for {Writer(businessType)} to send to their clients. " +
        "Write a compelling subject line and a warm, professional body of 300-500 words in 2-4 short paragraphs. " +
        "Format the body as simple HTML using only <p> and <strong> tags - no headings, images, links, or lists. " +
        "No financial promises or guarantees, no preamble. " +
        "Respond in exactly this format and nothing else:\n" +
        "SUBJECT: <subject line>\n" +
        "BODY:\n<html body>";

    public Task<AiActionReasonResult> GenerateActionReasonAsync(string situation, CancellationToken cancellationToken = default) =>
        CallAnthropicAsync(SystemPrompt, situation, 60, cancellationToken);

    public Task<AiActionReasonResult> DraftSocialPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default) =>
        CallAnthropicAsync(SocialPostSystemPrompt(businessType), $"Topic: {topic}", 120, cancellationToken);

    private static string BlogPostSystemPrompt(string? businessType) =>
        $"You draft a blog article for {Writer(businessType)}'s public website. " +
        "Write an engaging title, a one-to-two sentence summary for the blog listing, and a body of 500-800 words. " +
        "Format the body as simple HTML using only <p>, <strong> and <h3> tags - no images, links, or lists. " +
        "Educational and professional in tone; the advisor will review and edit before publishing. " +
        "Never make financial promises or guarantees, never give advice specific to an individual, no preamble. " +
        "Respond in exactly this format and nothing else:\nTITLE: <title>\nSUMMARY: <summary>\nBODY:\n<html body>";

    // The blog draft rides the same client, auth and usage recording as the newsletter draft; only
    // the prompt and the parse differ. Drafts are ALWAYS reviewed by the agent before publishing --
    // the button fills the editor, it never publishes -- because the authors are regulated advisers
    // and the author of record has to be the human.
    public async Task<AiBlogPostDraftResult> DraftBlogPostAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default)
    {
        var result = await CallAnthropicAsync(BlogPostSystemPrompt(businessType), $"Topic: {topic}", 1400, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Reason))
        {
            return new AiBlogPostDraftResult(null, null, null, result.InputTokens, result.OutputTokens) { Failure = FailureOf(result, null) };
        }
        var draft = ParseBlogDraft(result.Reason, result.InputTokens, result.OutputTokens);
        return draft with { Failure = FailureOf(result, draft.BodyHtml) };
    }

    // 683 (audit 2026-11-26, DAT-4): what the call itself said, or, when an answer came back with nothing in it to
    // use, an answer that could not be read (Anthropic ran it).
    private static AiFailure FailureOf(AiActionReasonResult call, string? usable) =>
        call.Failure != AiFailure.None ? call.Failure
        : string.IsNullOrWhiteSpace(usable) ? AiFailure.MayBeBilled
        : AiFailure.None;

    // Internal for tests: the HTTP client above has no seam, so the parse -- the part that can
    // actually be wrong in interesting ways -- is proven directly. This is its only call site.
    internal static AiBlogPostDraftResult ParseBlogDraft(string text, int inputTokens, int outputTokens)
    {
        var bodyIndex = text.IndexOf("BODY:", StringComparison.OrdinalIgnoreCase);
        if (bodyIndex < 0)
        {
            // The model ignored the format: hand the whole text to the agent as body to salvage.
            return new AiBlogPostDraftResult(null, null, text, inputTokens, outputTokens);
        }

        var head = text[..bodyIndex];
        var body = text[(bodyIndex + "BODY:".Length)..].Trim();

        var summaryIndex = head.IndexOf("SUMMARY:", StringComparison.OrdinalIgnoreCase);
        string? summary = null;
        if (summaryIndex >= 0)
        {
            summary = head[(summaryIndex + "SUMMARY:".Length)..].Trim();
            head = head[..summaryIndex];
        }

        var titleIndex = head.IndexOf("TITLE:", StringComparison.OrdinalIgnoreCase);
        var title = titleIndex >= 0 ? head[(titleIndex + "TITLE:".Length)..].Trim() : head.Trim();

        return new AiBlogPostDraftResult(
            string.IsNullOrWhiteSpace(title) ? null : title,
            summary, body, inputTokens, outputTokens);
    }

    public async Task<AiNewsletterDraftResult> DraftNewsletterAsync(string topic, string? businessType = null, CancellationToken cancellationToken = default)
    {
        var result = await CallAnthropicAsync(NewsletterSystemPrompt(businessType), $"Topic: {topic}", 900, cancellationToken);
        if (string.IsNullOrWhiteSpace(result.Reason))
        {
            return new AiNewsletterDraftResult(null, null, result.InputTokens, result.OutputTokens) { Failure = FailureOf(result, null) };
        }

        var text = result.Reason;
        var bodyIndex = text.IndexOf("BODY:", StringComparison.OrdinalIgnoreCase);
        if (bodyIndex < 0)
        {
            return new AiNewsletterDraftResult(null, text, result.InputTokens, result.OutputTokens);
        }

        var subjectPart = text[..bodyIndex];
        var subjectIndex = subjectPart.IndexOf("SUBJECT:", StringComparison.OrdinalIgnoreCase);
        var subject = subjectIndex >= 0
            ? subjectPart[(subjectIndex + "SUBJECT:".Length)..].Trim()
            : subjectPart.Trim();
        var body = text[(bodyIndex + "BODY:".Length)..].Trim();

        return new AiNewsletterDraftResult(subject, body, result.InputTokens, result.OutputTokens) { Failure = FailureOf(result, body) };
    }

    // 683 (audit 2026-11-26, DAT-4): every way this ends with nothing to use now says which kind it was (AiFailure).
    // Never ran, nothing charged: no key; no connection (the name was not found, the connection or its encryption
    // could not be made); Anthropic answered with an error status (it bills for answers, not for errors: 429 and
    // 529 overloaded, 5xx unavailable, 4xx refused). May have been billed: the 15-second wait ran out or the
    // connection broke after the request was on its way (Anthropic may still finish it), or a good answer came
    // back that could not be read.
    public Task<AiActionReasonResult> DraftFirstPagesAsync(string systemPrompt, string userMessage, CancellationToken cancellationToken = default) =>
        CallAnthropicAsync(systemPrompt, userMessage,
            ThinksByDefault(FirstPagesModelOf(_settings)) ? FirstPagesThinkingMaxTokens : FirstPagesMaxTokens,
            cancellationToken, LongHttp, FirstPagesModelOf(_settings));

    private async Task<AiActionReasonResult> CallAnthropicAsync(string systemPrompt, string userMessage, int maxTokens, CancellationToken cancellationToken, HttpClient? client = null, string? model = null)
    {
        if (!IsConfigured())
        {
            return AiActionReasonResult.Empty with { Failure = AiFailure.NotRun };
        }

        var answered = false;
        try
        {
            var useModel = string.IsNullOrWhiteSpace(model) ? Model : model;
            var messages = new[] { new { role = "user", content = userMessage } };
            var fallbacks = useModel != Model && TakesFallbacks(useModel);
            var payload = new Dictionary<string, object>
            {
                ["model"] = useModel, ["max_tokens"] = maxTokens, ["system"] = systemPrompt, ["messages"] = messages,
            };
            if (useModel != Model && ThinksByDefault(useModel)) payload["output_config"] = new { effort = "medium" };
            if (fallbacks) payload["fallbacks"] = "default";

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
            request.Headers.Add("x-api-key", _settings.AnthropicApiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");
            if (fallbacks) request.Headers.Add("anthropic-beta", FallbackBeta);
            request.Content = JsonContent.Create(payload);

            using var response = await (client ?? Http).SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // The status is the answer; a body that cannot be read changes nothing about it.
                var errorBody = string.Empty;
                try { errorBody = await response.Content.ReadAsStringAsync(cancellationToken); } catch (Exception) { }
                _logger.LogWarning("Anthropic API returned {StatusCode}: {Body}", response.StatusCode, errorBody);
                return AiActionReasonResult.Empty with { Failure = AiFailure.NotRun };
            }

            answered = true;
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            // The use is read first, so an answer whose text cannot be read still records what it cost.
            var inputTokens = json.TryGetProperty("usage", out var usage) && usage.TryGetProperty("input_tokens", out var inTok) ? inTok.GetInt32() : 0;
            var outputTokens = json.TryGetProperty("usage", out usage) && usage.TryGetProperty("output_tokens", out var outTok) ? outTok.GetInt32() : 0;
            // Declined by a safety classifier, the substitute included: an answer with nothing to use. It is told
            // apart in the log from an answer that could not be read.
            if (json.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String && stop.GetString() == "refusal")
            {
                _logger.LogWarning("Anthropic API declined the request (stop_reason refusal) on {Model}.", useModel);
                return new AiActionReasonResult(null, inputTokens, outputTokens) { Failure = AiFailure.MayBeBilled };
            }
            string? text = null;
            try
            {
                // The text blocks of the answer, whichever place they hold: a model that thinks first puts a
                // thinking block ahead of its text (822).
                text = string.Concat(json.GetProperty("content").EnumerateArray()
                    .Where(b => b.TryGetProperty("type", out var kind) && kind.GetString() == "text")
                    .Select(b => b.GetProperty("text").GetString()));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Anthropic API answered, but the answer held no text that could be read.");
            }
            var reason = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            return new AiActionReasonResult(reason, inputTokens, outputTokens) { Failure = reason == null ? AiFailure.MayBeBilled : AiFailure.None };
        }
        catch (HttpRequestException ex) when (!answered && ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError)
        {
            _logger.LogWarning(ex, "Anthropic API could not be reached; the request never left.");
            return AiActionReasonResult.Empty with { Failure = AiFailure.NotRun };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Anthropic API call failed.");
            return AiActionReasonResult.Empty with { Failure = AiFailure.MayBeBilled };
        }
    }

    private bool IsConfigured() =>
        !string.IsNullOrWhiteSpace(_settings.AnthropicApiKey)
        && !_settings.AnthropicApiKey.Contains("YOUR_ANTHROPIC", StringComparison.OrdinalIgnoreCase);
}
