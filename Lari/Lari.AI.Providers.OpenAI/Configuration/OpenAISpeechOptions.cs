namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>Settings of the OpenAI-compatible text-to-speech module (<c>POST {BaseUrl}/audio/speech</c>).</summary>
public sealed class OpenAISpeechOptions
{
    /// <summary>Module id: <c>openai-speech</c>.</summary>
    public const string ModuleName = "openai-speech";
    /// <summary>Default speech model: <c>gpt-4o-mini-tts</c>.</summary>
    public const string DefaultModel = "gpt-4o-mini-tts";
    /// <summary>Default voice: <c>alloy</c>.</summary>
    public const string DefaultVoice = "alloy";
    /// <summary>Default audio format: <c>mp3</c>.</summary>
    public const string DefaultResponseFormat = "mp3";
    /// <summary>Default <see cref="MaxTextCharacters"/>: 4096.</summary>
    public const int DefaultMaxTextCharacters = 4096;
    /// <summary>Default <see cref="MaxResponseBytes"/>: 25 MiB.</summary>
    public const long DefaultMaxResponseBytes = 25L * 1024 * 1024;

    /// <summary>Hosts the base URL may use when a tenant does not list its own.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["api.openai.com"];

    /// <summary>API key sent as a bearer token (parameter <c>ApiKey</c>, required).</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Base URL of the OpenAI-compatible endpoint (parameter <c>BaseUrl</c>), default <see cref="OpenAIOptions.DefaultBaseUrl"/>; must be https on a host of <see cref="AllowedBaseHosts"/>.</summary>
    public string BaseUrl { get; set; } = OpenAIOptions.DefaultBaseUrl;
    /// <summary>Speech model used when the request names none (parameter <c>Model</c>). Default <see cref="DefaultModel"/>.</summary>
    public string Model { get; set; } = DefaultModel;
    /// <summary>Voice used when the request names none (parameter <c>DefaultVoiceId</c>). Default <see cref="DefaultVoice"/>.</summary>
    public string DefaultVoiceId { get; set; } = DefaultVoice;
    /// <summary>Audio format used when the request names none (parameter <c>ResponseFormat</c>): <c>mp3</c>, <c>opus</c>, <c>aac</c>, <c>flac</c>, <c>wav</c> or <c>pcm</c>. Default <see cref="DefaultResponseFormat"/>.</summary>
    public string ResponseFormat { get; set; } = DefaultResponseFormat;

    /// <summary>Playback speed (0.25 to 4.0); null leaves the server default.</summary>
    public double? Speed { get; set; }

    /// <summary>Style instructions for models that accept them; null sends none.</summary>
    public string? Instructions { get; set; }

    /// <summary>Longest text accepted for one call, in characters (parameter <c>MaxTextCharacters</c>). Default <see cref="DefaultMaxTextCharacters"/>; positive.</summary>
    public int MaxTextCharacters { get; set; } = DefaultMaxTextCharacters;
    /// <summary>Deadline of the whole call, retries and waits included.</summary>
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>Maximum retries of a rate-limit or server answer (parameter <c>MaxRetries</c>). Default 2; between 0 and the host <see cref="OpenAISpeechHostPolicy.MaxRetries"/>.</summary>
    public int MaxRetries { get; set; } = 2;
    /// <summary>Base delay in seconds of the exponential retry backoff when the answer has no <c>Retry-After</c> (parameter <c>RetryBaseDelaySeconds</c>). Default 2; between 0 and the host <see cref="OpenAISpeechHostPolicy.MaxRetryBaseDelaySeconds"/>.</summary>
    public int RetryBaseDelaySeconds { get; set; } = 2;

    /// <summary>Longest wait a <c>Retry-After</c> answer can impose; set from the host policy.</summary>
    public int MaxRetryAfterSeconds { get; set; } = OpenAISpeechHostPolicy.DefaultMaxRetryAfterSeconds;

    /// <summary>The largest audio response, in bytes, that the client reads.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>Hosts (exact name or subdomain) the base URL may use: the host operator list, narrowed by the tenant.</summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;
}
