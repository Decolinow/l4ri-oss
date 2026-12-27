namespace Lari.AI.Providers.ElevenLabs.Configuration;

/// <summary>Settings of the <c>elevenlabs-media</c> module.</summary>
public sealed class ElevenLabsOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: the public ElevenLabs API, <c>https://api.elevenlabs.io</c>.</summary>
    public const string DefaultBaseUrl = "https://api.elevenlabs.io";
    /// <summary>Default <see cref="ModelId"/>: <c>eleven_flash_v2_5</c>.</summary>
    public const string DefaultModelId = "eleven_flash_v2_5";
    /// <summary>Default <see cref="OutputFormat"/> and <see cref="DesignOutputFormat"/>: <c>mp3_44100_128</c>.</summary>
    public const string DefaultOutputFormat = "mp3_44100_128";
    /// <summary>Default <see cref="DesignModelId"/>: <c>eleven_multilingual_ttv_v2</c>.</summary>
    public const string DefaultDesignModelId = "eleven_multilingual_ttv_v2";
    /// <summary>Default <see cref="MaxResponseBytes"/>: 50 MiB (52,428,800 bytes).</summary>
    public const long DefaultMaxResponseBytes = 50L * 1024 * 1024;

    /// <summary>Default <see cref="AllowedBaseHosts"/>: <c>elevenlabs.io</c>, which also admits its subdomains such as <c>api.elevenlabs.io</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["elevenlabs.io"];

    /// <summary>
    /// API key sent in the <c>xi-api-key</c> header; required (the module parameter is a secret). Read from
    /// <c>Modules:elevenlabs-media:ApiKey</c>, <c>Lari:Providers:ElevenLabs:ApiKey</c> or <c>ELEVENLABS_API_KEY</c> in host
    /// configuration, and redacted from every exception message.
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>API base URL. Default <see cref="DefaultBaseUrl"/>. It must be an absolute https URL whose host is on <see cref="AllowedBaseHosts"/>; this is checked when the options of a tenant are built.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Text-to-speech model used when the request names none. Default <see cref="DefaultModelId"/> (<c>eleven_flash_v2_5</c>); other ids such as <c>eleven_multilingual_v2</c> and <c>eleven_v3</c> are accepted as values.</summary>
    public string ModelId { get; set; } = DefaultModelId;
    /// <summary>Voice used when the request carries no voice profile id. Default empty; a request with neither fails with <see cref="ArgumentException"/>.</summary>
    public string DefaultVoiceId { get; set; } = string.Empty;
    /// <summary>Speech output format (<c>codec_samplerate[_bitrate]</c>, for example <c>mp3_44100_128</c>) used when the request names none. Default <see cref="DefaultOutputFormat"/>.</summary>
    public string OutputFormat { get; set; } = DefaultOutputFormat;
    /// <summary>Text-to-voice model of voice design previews. Default <see cref="DefaultDesignModelId"/>.</summary>
    public string DesignModelId { get; set; } = DefaultDesignModelId;
    /// <summary>Output format of voice design previews, same syntax as <see cref="OutputFormat"/>. Default <see cref="DefaultOutputFormat"/>.</summary>
    public string DesignOutputFormat { get; set; } = DefaultOutputFormat;
    /// <summary>Voice stability sent as <c>voice_settings.stability</c>. Default 0.55; a request setting <c>stability</c> overrides it, and a value outside 0 to 1 is rejected when the request is sent.</summary>
    public double Stability { get; set; } = 0.55;
    /// <summary>Similarity boost sent as <c>voice_settings.similarity_boost</c>. Default 0.75; a request setting <c>similarity_boost</c> overrides it; the range 0 to 1 is enforced when the request is sent.</summary>
    public double SimilarityBoost { get; set; } = 0.75;
    /// <summary>Style exaggeration sent as <c>voice_settings.style</c>. Default 0; a request setting <c>style</c> overrides it; the range 0 to 1 is enforced when the request is sent.</summary>
    public double Style { get; set; } = 0.0;
    /// <summary>Speech speed sent as <c>voice_settings.speed</c>. Default 1.0; a request setting <c>speed</c> overrides it; the range 0.7 to 1.2 is enforced when the request is sent.</summary>
    public double Speed { get; set; } = 1.0;
    /// <summary>Value of <c>apply_text_normalization</c> sent with every speech request: <c>auto</c> (default), <c>on</c> or <c>off</c>. The value is passed on as configured, not validated by the client.</summary>
    public string ApplyTextNormalization { get; set; } = "auto";
    /// <summary>Longest text, in characters, of one speech request. Default 10,000; a longer text is rejected with <see cref="ArgumentException"/> before any call. The factory accepts only positive values.</summary>
    public int MaxTextCharacters { get; set; } = 10000;
    /// <summary>Timeout of one HTTP call (including reading the body) in seconds, applied to each attempt. Default 120. A timeout is never retried because the call may already have been billed.</summary>
    public int TimeoutSeconds { get; set; } = 120;
    /// <summary>Longest <c>Retry-After</c> in seconds that is waited out before a retry; a longer one ends the call with the rate-limit failure. Default 60; the factory accepts positive values only.</summary>
    public int MaxRetryAfterSeconds { get; set; } = 60;
    /// <summary>Retries after a rate-limit (429, 409) or server (5xx) answer. Default 3; 0 turns retries off. The factory accepts 0 or more.</summary>
    public int MaxRetries { get; set; } = 3;
    /// <summary>Base of the exponential retry delay in seconds: attempt <c>n</c> (from 0) waits <c>base * 2^n</c> unless the answer carries <c>Retry-After</c>. Default 2. The factory accepts 0 or more.</summary>
    public int RetryBaseDelaySeconds { get; set; } = 2;

    /// <summary>The largest audio response, in bytes, the client reads.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>
    /// Hosts the <see cref="BaseUrl"/> may point to. An entry matches the host itself and any of its subdomains.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;

    /// <summary>Asks ElevenLabs not to retain the text or audio. Speech sends <c>enable_logging=false</c>; voice design has no such setting. The request flag wins.</summary>
    public bool ZeroRetention { get; set; }
}
