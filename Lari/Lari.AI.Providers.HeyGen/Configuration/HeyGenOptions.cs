namespace Lari.AI.Providers.HeyGen.Configuration;

/// <summary>Settings of the <c>heygen-media</c> module.</summary>
public sealed class HeyGenOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>https://api.heygen.com</c>.</summary>
    public const string DefaultBaseUrl = "https://api.heygen.com";
    /// <summary>Default <see cref="MaxDownloadBytes"/>: 500,000,000 bytes.</summary>
    public const long DefaultMaxDownloadBytes = 500_000_000;

    /// <summary>Hosts a result may be downloaded from; an entry matches the host itself and its subdomains.</summary>
    public static readonly IReadOnlyList<string> DefaultDownloadHostAllowlist = ["heygen.ai"];

    /// <summary>API key sent to HeyGen; required (the module parameter is a secret). Read from <c>Modules:heygen-media:ApiKey</c>, <c>Lari:Providers:HeyGen:ApiKey</c> or <c>HEYGEN_API_KEY</c> in host configuration, and redacted from error messages.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Base URL of the HeyGen API. Default <see cref="DefaultBaseUrl"/>.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>The <c>type</c> of the create-video request when no stored avatar is used.</summary>
    public string Mode { get; set; } = "image";

    /// <summary>Output resolution when the request names none: <c>720p</c> (default) or <c>1080p</c>; any other value is refused when a request is submitted.</summary>
    public string Resolution { get; set; } = "720p";
    /// <summary>Output aspect ratio when the request names none: <c>9:16</c> (default) or <c>16:9</c>; any other value is refused when a request is submitted.</summary>
    public string AspectRatio { get; set; } = "9:16";
    /// <summary>Framing of the image in the video when the request names none: <c>cover</c> (default) or <c>contain</c>; any other value is refused when a request is submitted.</summary>
    public string Fit { get; set; } = "cover";

    /// <summary>Engine id sent with the request as <c>engine.type</c>. Empty means no engine is sent; accepted values depend on the account.</summary>
    public string Engine { get; set; } = string.Empty;

    /// <summary>Expressiveness sent with the request. Empty means it is not sent.</summary>
    public string Expressiveness { get; set; } = string.Empty;

    /// <summary>Voice used for a script when a request names none.</summary>
    public string DefaultVoiceId { get; set; } = string.Empty;

    /// <summary>Seconds between two status checks of the synchronous call; 0 polls without a pause. Default 5; the factory accepts positive values only.</summary>
    public int PollIntervalSeconds { get; set; } = 5;
    /// <summary>Largest number of status checks of the synchronous call before it gives up (the video can still be fetched with its handle). Default 240, which is 20 minutes at the default interval; at least 1 is used.</summary>
    public int MaxPollAttempts { get; set; } = 240;
    /// <summary>Timeout in seconds of one HTTP call to HeyGen and of the download of a result. Default 1800; the factory accepts positive values only.</summary>
    public int TimeoutSeconds { get; set; } = 1800;
    /// <summary>Longest <c>Retry-After</c> in seconds that is waited out before a retry; a longer one ends the call with the rate-limit failure. Default 60; the factory accepts positive values only.</summary>
    public int MaxRetryAfterSeconds { get; set; } = 60;
    /// <summary>Longest video in seconds that a request may ask for; a request <c>DurationSeconds</c> must be from 1 to this value. Default 180.</summary>
    public int MaxDurationSeconds { get; set; } = 180;

    /// <summary>Allows image and audio bytes to be uploaded as assets. When false a request with bytes is refused.</summary>
    public bool PreferAssetUpload { get; set; } = true;

    /// <summary>Allows a request to name a stored avatar (<c>AvatarId</c>).</summary>
    public bool EnablePersistentAvatars { get; set; }

    /// <summary>Hosts a result (video, thumbnail, subtitle) may be downloaded from; an entry matches the host itself and its subdomains. Default <see cref="DefaultDownloadHostAllowlist"/>. The host operator list is set in <c>Lari:Providers:HeyGen:DownloadHostAllowlist</c> and a tenant value can only narrow it.</summary>
    public IReadOnlyList<string> DownloadHostAllowlist { get; set; } = DefaultDownloadHostAllowlist;
    /// <summary>Largest result downloaded, in bytes. Default <see cref="DefaultMaxDownloadBytes"/>; the factory accepts positive values only.</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;
}
