namespace Lari.AI.Providers.VoiceStudio.Configuration;

/// <summary>
/// Tenant-level connection and resource limits for a VoiceStudio service. The hosts <see cref="BaseUrl"/> may name are
/// the operator's <see cref="VoiceStudioHostPolicy"/>.
/// </summary>
public sealed class VoiceStudioOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>http://localhost:3900</c>. It is accepted only when the operator lists <c>localhost</c> and sets <c>AllowInsecureLoopback</c>.</summary>
    public const string DefaultBaseUrl = "http://localhost:3900";
    /// <summary>Default <see cref="ModelId"/>: <c>tts-1</c>, which asks the service to use its active engine.</summary>
    public const string DefaultModelId = "tts-1";
    /// <summary>Default <see cref="OutputFormat"/>: <c>mp3</c>.</summary>
    public const string DefaultOutputFormat = "mp3";
    /// <summary>Default <see cref="TimeoutSeconds"/>: 1200 seconds (20 minutes), to cover a cold model start.</summary>
    public const int DefaultTimeoutSeconds = 1200;
    /// <summary>Default <see cref="MaxTextCharacters"/>: 4096 characters.</summary>
    public const int DefaultMaxTextCharacters = 4096;
    /// <summary>Default <see cref="MaxRequestBytes"/> and <see cref="MaxResponseBytes"/>: 50 MiB (52,428,800 bytes).</summary>
    public const long DefaultMaxAudioBytes = 50L * 1024 * 1024;

    /// <summary>Root URL of the VoiceStudio service. Default <see cref="DefaultBaseUrl"/>. It must be an https URL on a host listed in <see cref="VoiceStudioHostPolicy.AllowedBaseHosts"/> (http only for a loopback host when <see cref="VoiceStudioHostPolicy.AllowInsecureLoopback"/> is set); this is checked when the client is created.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Optional bearer key sent in the <c>Authorization</c> header; no header is sent when it is empty. Default empty. The module parameter is a secret.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Speech engine id sent as <c>model</c> when the request names none; <c>tts-1</c> (default) selects the active engine of the service. Nothing is sent when it is blank.</summary>
    public string ModelId { get; set; } = DefaultModelId;
    /// <summary>Audio format of the speech response when the request names none: <c>mp3</c> (default), <c>opus</c>, <c>aac</c>, <c>flac</c>, <c>wav</c> or <c>pcm</c>. Any other value is refused when the options are built.</summary>
    public string OutputFormat { get; set; } = DefaultOutputFormat;
    /// <summary>Timeout in seconds of one speech or voice-cloning call, including reading the response. Default <see cref="DefaultTimeoutSeconds"/>; the factory accepts positive values only.</summary>
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;
    /// <summary>Longest text, in characters, of one synthesis request. Default <see cref="DefaultMaxTextCharacters"/>; longer text is rejected before the call. Positive values only.</summary>
    public int MaxTextCharacters { get; set; } = DefaultMaxTextCharacters;
    /// <summary>Largest reference audio, in bytes, uploaded for voice cloning. Default <see cref="DefaultMaxAudioBytes"/>. Positive values only.</summary>
    public long MaxRequestBytes { get; set; } = DefaultMaxAudioBytes;
    /// <summary>Largest audio response read, in bytes. Default <see cref="DefaultMaxAudioBytes"/>. Positive values only.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxAudioBytes;
}
