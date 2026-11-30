namespace Lari.AI.Providers.Pollinations.Configuration;

/// <summary>
/// Settings of one Pollinations endpoint. For tenant modules they come from the <c>pollinations</c> module parameters; for the host default they
/// are read from <c>Modules:pollinations:*</c> or <c>Lari:Providers:Pollinations:*</c> (and, for some keys, <c>POLLINATIONS_*</c> environment variables).
/// Numeric settings that are missing or not positive fall back to their defaults.
/// </summary>
public sealed class PollinationsOptions
{
    /// <summary>Default API base URL: <c>https://gen.pollinations.ai</c>.</summary>
    public const string DefaultBaseUrl = "https://gen.pollinations.ai";
    /// <summary>Default chat model id: <c>openai/gpt-oss-20b</c>.</summary>
    public const string DefaultChatModel = "openai/gpt-oss-20b";
    /// <summary>Default embedding model id: <c>openai-3-small</c>.</summary>
    public const string DefaultEmbedModel = "openai-3-small";
    /// <summary>Default image model id: <c>zimage</c>.</summary>
    public const string DefaultImageModel = "zimage";
    /// <summary>Default video model id: <c>veo</c>.</summary>
    public const string DefaultVideoModel = "veo";
    /// <summary>Default speech model id: <c>openai/tts-1</c>.</summary>
    public const string DefaultSpeechModel = "openai/tts-1";

    /// <summary>Optional secret key sent as a bearer token. Empty (default) means requests are sent without authorization.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>API base URL. Default <see cref="DefaultBaseUrl"/>. Must be https on a host of the operator list when built from tenant configuration.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Default chat model, used when the request names no model. Default <see cref="DefaultChatModel"/>.</summary>
    public string Model { get; set; } = DefaultChatModel;
    /// <summary>Embedding model used when the generation options name none. Default <see cref="DefaultEmbedModel"/>.</summary>
    public string EmbedModel { get; set; } = DefaultEmbedModel;
    /// <summary>Image model used for generation and editing. Default <see cref="DefaultImageModel"/>.</summary>
    public string ImageModel { get; set; } = DefaultImageModel;
    /// <summary>Video model used for text-to-video and image-to-video. Default <see cref="DefaultVideoModel"/>.</summary>
    public string VideoModel { get; set; } = DefaultVideoModel;
    /// <summary>Speech model used when the request names no model. Default <see cref="DefaultSpeechModel"/>.</summary>
    public string SpeechModel { get; set; } = DefaultSpeechModel;
    /// <summary>Timeout in seconds for chat, embedding and model-discovery requests. Default 300; must be positive.</summary>
    public int TextTimeoutSeconds { get; set; } = 300;
    /// <summary>Timeout in seconds for image generation and editing requests. Default 600; must be positive.</summary>
    public int ImageTimeoutSeconds { get; set; } = 600;
    /// <summary>Timeout in seconds for video generation requests. Default 1200; must be positive.</summary>
    public int VideoTimeoutSeconds { get; set; } = 1200;
    /// <summary>Timeout in seconds for speech synthesis requests. Default 300; must be positive.</summary>
    public int AudioTimeoutSeconds { get; set; } = 300;
    /// <summary>Maximum attempts for retried requests (429, 502, 503, 504 and connection errors). Default 3; must be positive. Only model discovery retries; generation requests are sent once.</summary>
    public int MaxRetries { get; set; } = 3;
    /// <summary>Base delay in seconds for the exponential retry backoff (doubles per attempt, capped at 60 s; a <c>Retry-After</c> header takes precedence). Default 2; must be positive.</summary>
    public int RetryBaseDelaySeconds { get; set; } = 2;
}
