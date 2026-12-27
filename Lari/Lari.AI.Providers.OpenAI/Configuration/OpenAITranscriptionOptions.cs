namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>Settings of the OpenAI-compatible speech-to-text client (<c>POST {BaseUrl}/audio/transcriptions</c>).</summary>
public sealed class OpenAITranscriptionOptions
{
    /// <summary>Module name of the transcription client: <c>openai-transcription</c>.</summary>
    public const string ModuleName = "openai-transcription";

    /// <summary>Default transcription model: <c>whisper-1</c>, the one that returns timed segments.</summary>
    public const string DefaultModel = "whisper-1";

    /// <summary>Default <see cref="MaxAudioBytes"/>: 25 MiB, the limit of the endpoint.</summary>
    public const long DefaultMaxAudioBytes = 25L * 1024 * 1024;

    /// <summary>Default <see cref="MaxResponseBytes"/>: 8 MiB.</summary>
    public const long DefaultMaxResponseBytes = 8L * 1024 * 1024;

    /// <summary>API key sent as a bearer token (required).</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Base URL of the OpenAI-compatible endpoint; must be https on a host of <see cref="AllowedBaseHosts"/>.</summary>
    public string BaseUrl { get; set; } = OpenAIOptions.DefaultBaseUrl;

    /// <summary>Model used when the request names none. Default <see cref="DefaultModel"/>.</summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>Deadline of the whole call in seconds. A transcription is paid for, so it is never retried.</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>The largest audio file, in bytes, the client sends.</summary>
    public long MaxAudioBytes { get; set; } = DefaultMaxAudioBytes;

    /// <summary>The largest answer, in bytes, the client reads.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>Hosts (exact name or subdomain) the base URL may use.</summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>Hosts allowed by default: <c>api.openai.com</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = OpenAISpeechOptions.DefaultAllowedBaseHosts;
}
