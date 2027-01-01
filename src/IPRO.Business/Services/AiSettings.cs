namespace IPRO.Business.Services;

public class AiSettings
{
    public string AnthropicApiKey { get; set; } = string.Empty;
    // 822 (decisions 97 and 98): the model that drafts a website's first pages (Ai:FirstPagesModel). Empty means
    // the one the owner chose after reading drafts side by side (AnthropicAiSuggestionService.FirstPagesDefaultModel).
    public string FirstPagesModel { get; set; } = string.Empty;
}
