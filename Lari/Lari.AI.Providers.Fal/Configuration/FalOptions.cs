namespace Lari.AI.Providers.Fal.Configuration;

/// <summary>Settings of the <c>fal-media</c> module.</summary>
public sealed class FalOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: the fal queue, <c>https://queue.fal.run</c>.</summary>
    public const string DefaultBaseUrl = "https://queue.fal.run";
    /// <summary>Default <see cref="ModelId"/>: <c>fal-ai/kling-video/v2.6/pro/image-to-video</c>.</summary>
    public const string DefaultModelId = "fal-ai/kling-video/v2.6/pro/image-to-video";
    /// <summary>Default <see cref="NegativePrompt"/>: <c>face drift, distorted hands, extra fingers, changed hairstyle</c>.</summary>
    public const string DefaultNegativePrompt = "face drift, distorted hands, extra fingers, changed hairstyle";
    /// <summary>Default <see cref="MaxDownloadBytes"/>: 200,000,000 bytes.</summary>
    public const long DefaultMaxDownloadBytes = 200_000_000;

    /// <summary>Hosts the <see cref="BaseUrl"/> may use by default: <c>fal.run</c> and its subdomains, which covers <c>queue.fal.run</c>.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["fal.run"];

    /// <summary>Hosts a result may be downloaded from; an entry matches the host itself and its subdomains.</summary>
    public static readonly IReadOnlyList<string> DefaultDownloadHostAllowlist = ["fal.media"];

    /// <summary>API key sent as <c>Authorization: Key ...</c>; required (the module parameter is a secret). Read from <c>Modules:fal-media:ApiKey</c>, <c>Lari:Providers:Fal:ApiKey</c> or <c>FAL_KEY</c> in host configuration, and redacted from error messages.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Base URL of the fal queue; the model path is appended to it. Default <see cref="DefaultBaseUrl"/>. The status, response and cancel URLs fal returns must be https URLs on the same host as this value.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>fal model path appended to <see cref="BaseUrl"/> on submit, for example <c>fal-ai/name/version</c>. Default <see cref="DefaultModelId"/>.</summary>
    public string ModelId { get; set; } = DefaultModelId;
    /// <summary>Terms sent as <c>negative_prompt</c> with every render. Default <see cref="DefaultNegativePrompt"/>.</summary>
    public string NegativePrompt { get; set; } = DefaultNegativePrompt;

    /// <summary>Native audio of the generated video. Off by default.</summary>
    public bool GenerateAudio { get; set; }

    /// <summary>Sent as <c>enable_safety_checker</c>, the fal safety checker of the render. Default <see langword="true"/>.</summary>
    public bool EnableSafetyChecker { get; set; } = true;
    /// <summary>Seconds between two status checks while the synchronous call waits for a render. Default 3; 0 polls without a pause. The factory accepts positive values only.</summary>
    public int PollIntervalSeconds { get; set; } = 3;
    /// <summary>Largest number of status checks of the synchronous call before it gives up (the render can still be fetched with its handle). Default 200, which is 10 minutes at the default interval. At least 1 is used.</summary>
    public int MaxPollAttempts { get; set; } = 200;
    /// <summary>Seconds a request may wait in the fal queue before it starts, sent as the <c>X-Fal-Request-Timeout</c> header of the submit call. Default 600.</summary>
    public int StartTimeoutSeconds { get; set; } = 600;
    /// <summary>Timeout in seconds of one HTTP call to fal and of the result download. Default 900.</summary>
    public int TimeoutSeconds { get; set; } = 900;
    /// <summary>Longest <c>Retry-After</c> in seconds that is waited out before a retry; a longer one ends the call with the rate-limit failure. Default 60; the factory accepts positive values only.</summary>
    public int MaxRetryAfterSeconds { get; set; } = 60;
    /// <summary>Longest video in seconds that a request may ask for, on top of the fixed 5 or 10 second durations the client supports. Default 10.</summary>
    public int MaxDurationSeconds { get; set; } = 10;
    /// <summary>
    /// Hosts the <see cref="BaseUrl"/> of a tenant client may use (exact name or subdomain), read from
    /// <c>Lari:Providers:Fal:AllowedBaseHosts</c>. The API key is sent to that host, so a tenant value outside the list is rejected
    /// when the client is created. Default <see cref="DefaultAllowedBaseHosts"/>.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;
    /// <summary>Hosts a result may be downloaded from (an entry matches the host itself and its subdomains). Default <see cref="DefaultDownloadHostAllowlist"/>; the host operator list is set in <c>Lari:Providers:Fal:DownloadHostAllowlist</c> and a tenant value can only narrow it.</summary>
    public IReadOnlyList<string> DownloadHostAllowlist { get; set; } = DefaultDownloadHostAllowlist;
    /// <summary>Largest result downloaded, in bytes. Default <see cref="DefaultMaxDownloadBytes"/>; the factory accepts positive values only.</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;
}
