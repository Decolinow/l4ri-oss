namespace Lari.AI.Providers.ZAI.Configuration;

/// <summary>
/// Configuration options for the Z.ai chat client.
/// </summary>
public sealed class ZAIOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>https://api.z.ai/api/paas/v4</c>.</summary>
    public const string DefaultBaseUrl = "https://api.z.ai/api/paas/v4";

    /// <summary>API key from Z.ai dashboard.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// The model of the module's pre-filled configuration: GLM-4.7-FlashX, the cheapest paid GLM text model
    /// ($0.07 input and $0.40 output per million tokens; docs.z.ai/guides/overview/pricing, verified 2026-11-25).
    /// The free GLM-4.7-Flash and GLM-4.5-Flash have rate limits that the docs do not publish (they are shown in the
    /// Z.ai console), so a paid model is the default; glm-4.6v-flashx lists less but is a vision model.
    /// </summary>
    public const string DefaultModel = "glm-4.7-flashx";

    /// <summary>
    /// Z.ai chat model identifier.
    /// </summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>
    /// Z.ai embedding model identifier. When empty, the embedding generator
    /// falls back to <see cref="Model"/>.
    /// </summary>
    public string EmbeddingModel { get; set; } = string.Empty;

    /// <summary>
    /// Z.ai API base URL. Defaults to
    /// <c>https://api.z.ai/api/paas/v4</c> (the OpenAI-compatible endpoint that
    /// serves embeddings; the global <c>https://api.z.ai/v1</c> prefix does not).
    /// </summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>
    /// How many times a request is sent again when Z.ai could not serve it now (HTTP 408, 429, 502, 503, 504, or no answer at all) before any of
    /// the answer was read. A request that already started streaming is never repeated. 0 sends once. Default 2.
    /// </summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>The wait before the first repeat, in milliseconds; each further repeat waits twice as long, at most 30 seconds. A <c>Retry-After</c> of up to 60 seconds is obeyed. Default 500.</summary>
    public int RetryBaseDelayMs { get; set; } = 500;

    /// <summary>A streamed answer with no line for this long is abandoned, in seconds. 0 waits without limit. Default 120.</summary>
    public int StreamIdleTimeoutSeconds { get; set; } = 120;
}
