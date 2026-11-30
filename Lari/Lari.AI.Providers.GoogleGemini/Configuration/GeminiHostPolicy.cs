namespace Lari.AI.Providers.GoogleGemini.Configuration;

/// <summary>
/// Rules only the host operator sets, in host configuration (<c>Lari:Providers:GoogleGemini</c>). A tenant cannot widen
/// them through module parameters: it can only ask for a lower limit, a lower tier or a narrower host list. The provider
/// never generates above these ceilings, whatever a tenant or a request asks for.
/// </summary>
public sealed class GeminiHostPolicy
{
    /// <summary>Configuration section of the host policy: <c>Lari:Providers:GoogleGemini</c>.</summary>
    public const string ConfigurationSection = "Lari:Providers:GoogleGemini";

    /// <summary>Default <see cref="MaxImageSize"/>: <c>2K</c>.</summary>
    public const string DefaultMaxImageSize = "2K";
    /// <summary>Default <see cref="MaxVideoResolution"/>: <c>720p</c>.</summary>
    public const string DefaultMaxVideoResolution = "720p";
    /// <summary>Default <see cref="MaxVideoDurationSeconds"/>: 10 seconds.</summary>
    public const int DefaultMaxVideoDurationSeconds = 10;
    /// <summary>Upper bound for <see cref="MaxVideoDurationSeconds"/> whatever the host configures: 15 seconds (the model limit).</summary>
    public const int HardMaxVideoDurationSeconds = 15;
    /// <summary>Default <see cref="MaxImageCount"/>: 4.</summary>
    public const int DefaultMaxImageCount = 4;
    /// <summary>Default <see cref="MaxResponseBytes"/>: 64 MiB.</summary>
    public const long DefaultMaxResponseBytes = 64L * 1024 * 1024;
    /// <summary>Default <see cref="MaxRequestBytes"/>: 20 MiB.</summary>
    public const long DefaultMaxRequestBytes = 20L * 1024 * 1024;
    /// <summary>Default <see cref="MaxInlineVideoBytes"/>: 4 MiB.</summary>
    public const long DefaultMaxInlineVideoBytes = 4L * 1024 * 1024;
    /// <summary>Default <see cref="MaxDownloadBytes"/>: 200,000,000 bytes.</summary>
    public const long DefaultMaxDownloadBytes = 200_000_000;
    /// <summary>Default <see cref="MaxTimeoutSeconds"/>: 900 seconds.</summary>
    public const int DefaultMaxTimeoutSeconds = 900;
    /// <summary>Default <see cref="MaxRetries"/>: 4.</summary>
    public const int DefaultMaxRetries = 4;
    /// <summary>Default <see cref="MaxRetryAfterSeconds"/>: 60 seconds.</summary>
    public const int DefaultMaxRetryAfterSeconds = 60;

    /// <summary>
    /// Hosts the <c>BaseUrl</c> may use (exact name or subdomain). The API key is sent to this host, so a tenant value can
    /// only narrow the list. An IP literal, <c>localhost</c> or a <c>*.localhost</c> name is accepted only when listed here
    /// by its exact name.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = GeminiOptions.DefaultAllowedBaseHosts;

    /// <summary>Hosts a generated video may be downloaded from; a tenant <c>AllowedDownloadHosts</c> can only narrow it.</summary>
    public IReadOnlyList<string> AllowedDownloadHosts { get; set; } = GeminiOptions.DefaultAllowedDownloadHosts;

    /// <summary>Largest image size ever requested (<c>1K</c>, <c>2K</c> or <c>4K</c>). Default <c>2K</c>.</summary>
    public string MaxImageSize { get; set; } = DefaultMaxImageSize;

    /// <summary>Highest video resolution ever requested. Default <c>720p</c>; 1080p and 4K are upscaled and cost more.</summary>
    public string MaxVideoResolution { get; set; } = DefaultMaxVideoResolution;

    /// <summary>Longest video in seconds. Default 10; the model itself stops at <see cref="HardMaxVideoDurationSeconds"/>.</summary>
    public int MaxVideoDurationSeconds { get; set; } = DefaultMaxVideoDurationSeconds;

    /// <summary>Largest number of images of one request (one service call each).</summary>
    public int MaxImageCount { get; set; } = DefaultMaxImageCount;

    /// <summary>Ceiling of the <c>MaxResponseBytes</c> a call may read.</summary>
    public long MaxResponseBytes { get; set; } = DefaultMaxResponseBytes;

    /// <summary>Largest request body, reference images included.</summary>
    public long MaxRequestBytes { get; set; } = DefaultMaxRequestBytes;

    /// <summary>Largest video accepted as inline base64 instead of a downloaded file.</summary>
    public long MaxInlineVideoBytes { get; set; } = DefaultMaxInlineVideoBytes;

    /// <summary>Ceiling of the <c>MaxDownloadBytes</c> a tenant can ask for.</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;

    /// <summary>Ceiling of the timeouts a tenant can ask for, in seconds.</summary>
    public int MaxTimeoutSeconds { get; set; } = DefaultMaxTimeoutSeconds;

    /// <summary>Ceiling of the <c>MaxRetries</c> a tenant can ask for.</summary>
    public int MaxRetries { get; set; } = DefaultMaxRetries;

    /// <summary>Longest wait a <c>Retry-After</c> answer can impose. A longer wait is not slept: the call fails with the quota error.</summary>
    public int MaxRetryAfterSeconds { get; set; } = DefaultMaxRetryAfterSeconds;

    /// <summary>
    /// Lets a tenant keep interactions at the service (<c>StoreInteractions=true</c>, up to 55 days on the paid plan).
    /// Off by default: the service then stores nothing, which also rules out background renders and <c>SubmitAsync</c>.
    /// </summary>
    public bool AllowStoreInteractions { get; set; }

    /// <summary>Turns the connect-time destination guard off for a host behind a private egress proxy.</summary>
    public bool AllowPrivateDestinations { get; set; }
}
