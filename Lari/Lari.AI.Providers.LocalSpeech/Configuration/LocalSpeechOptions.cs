namespace Lari.AI.Providers.LocalSpeech.Configuration;

/// <summary>Tenant-level connection and limits for the voice-realtime service.</summary>
public sealed class LocalSpeechOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>http://localhost:9120</c>.</summary>
    public const string DefaultBaseUrl = "http://localhost:9120";
    /// <summary>Default <see cref="DefaultVoice"/>: <c>pf_dora</c>, a Brazilian Portuguese voice.</summary>
    public const string DefaultVoiceId = "pf_dora";
    /// <summary>Default <see cref="TimeoutSeconds"/>: 60 seconds.</summary>
    public const int DefaultTimeoutSeconds = 60;
    /// <summary>Default <see cref="MaxTextCharacters"/>, the service's own limit: 3000.</summary>
    public const int DefaultMaxTextCharacters = 3000;
    /// <summary>Default <see cref="MaxAudioBytes"/>, the service's own limit: 25 MiB.</summary>
    public const long DefaultMaxAudioBytes = 25L * 1024 * 1024;
    /// <summary>Default <see cref="MaxResponseBytes"/>: 50 MiB.</summary>
    public const long DefaultMaxResponseBytes = 50L * 1024 * 1024;

    /// <summary>Root URL of the service. Its host must be accepted by <see cref="LocalSpeechHostPolicy"/>.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Voice used for Portuguese, or unspecified-language, requests that name none.</summary>
    public string DefaultVoice { get; set; } = DefaultVoiceId;
    /// <summary>Timeout in seconds of one call, and of opening a streaming session.</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;
    /// <summary>Longest text of one speech request.</summary>
    public int MaxTextCharacters { get; set; } = DefaultMaxTextCharacters;
    /// <summary>Largest audio sent for transcription.</summary>
    public long MaxAudioBytes { get; set; } = DefaultMaxAudioBytes;
    /// <summary>Largest response read.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;
}
