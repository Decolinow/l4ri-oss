namespace Lari.AI.Providers.OpenRouter.Configuration;

/// <summary>
/// Configuration options for the OpenRouter chat client.
/// API key and model are the only required values; everything else has sensible defaults.
/// </summary>
public sealed class OpenRouterOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>https://openrouter.ai/api/v1</c>.</summary>
    public const string DefaultBaseUrl = "https://openrouter.ai/api/v1";
    /// <summary>
    /// google/gemini-3.5-flash-lite: $0.30 input and $2.50 output per million tokens with tool calling and streaming.
    /// It was cheap and reliable in real runs (answers, tool calls the runtime accepts), while the earlier default
    /// openai/gpt-oss-20b (cheaper, $0.03 and $0.13) gave empty answers and tool arguments the runtime rejects.
    /// A paid model is the default because free models are limited to 20 requests a minute and 50 a day on an account
    /// with fewer than 10 credits (openrouter.ai/docs/api/reference/limits) and openrouter/free picks a model at
    /// random; a user without credits can type openrouter/free.
    /// </summary>
    public const string DefaultModel = "google/gemini-3.5-flash-lite";
    /// <summary>Default <see cref="EmbedModel"/>: <c>openai/text-embedding-3-small</c>.</summary>
    public const string DefaultEmbedModel = "openai/text-embedding-3-small";

    /// <summary>API key from https://openrouter.ai/keys</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// OpenRouter model identifier, e.g. "openai/gpt-4o-mini" or "anthropic/claude-3-haiku".
    /// See https://openrouter.ai/models for available models.
    /// </summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>OpenRouter embedding model identifier.</summary>
    public string EmbedModel { get; set; } = DefaultEmbedModel;

    /// <summary>
    /// Maximum time to wait for a provider request. Local inference can take longer than hosted APIs.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>OpenRouter API base URL. Defaults to https://openrouter.ai/api/v1</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>
    /// Optional site name sent in the X-Title header.
    /// Used by OpenRouter for attribution on their leaderboards.
    /// </summary>
    public string? SiteName { get; set; }

    /// <summary>
    /// Optional site URL sent in the HTTP-Referer header.
    /// Used by OpenRouter for attribution on their leaderboards.
    /// </summary>
    public string? SiteUrl { get; set; }
}
