namespace Lari.AI.Providers.Google.Configuration;

/// <summary>
/// Settings of one <c>google-media</c> (Imagen and Veo) module. For tenant modules they come from the module parameters; for the host default they are read from
/// <c>Modules:google-media:*</c> (and <c>GOOGLE_PROJECT_ID</c> for the project). Numeric parameters that are missing or not positive fall back to their defaults.
/// </summary>
public sealed class GoogleMediaOptions
{
    // The module ships no model defaults. A Vertex model id can be retired or still in preview, so each
    // deployment names the ids it has verified for its own project. A client call made while the id it needs is
    // empty fails with GoogleMediaErrorCodes.ModelNotConfigured before any request is sent.

    /// <summary>Google Cloud project id (parameter <c>ProjectId</c>, required for tenant modules). Empty by default.</summary>
    public string ProjectId { get; set; } = string.Empty;
    /// <summary>Vertex AI region (parameter <c>Location</c>). Default <c>us-central1</c>.</summary>
    public string Location { get; set; } = "us-central1";
    /// <summary>Imagen model id for text-to-image. Empty by default; set it explicitly.</summary>
    public string ImagenModel { get; set; } = string.Empty;

    /// <summary>Imagen model id for edits and for generation with reference images. Empty by default; set it explicitly.</summary>
    public string ImagenEditModel { get; set; } = string.Empty;

    /// <summary>Veo model id for video generation. Empty by default; set it explicitly.</summary>
    public string VideoModel { get; set; } = string.Empty;
    /// <summary>The default Veo output resolution: <c>720p</c>.</summary>
    public const string DefaultVideoResolution = "720p";

    /// <summary>Veo output resolution sent with every request (parameter <c>VideoResolution</c>): <c>720p</c> (the default), <c>1080p</c> or <c>4k</c>; a higher resolution costs more and needs a model that supports it.</summary>
    public string VideoResolution { get; set; } = DefaultVideoResolution;

    /// <summary>Vertex AI REST base URL (parameter <c>BaseUrl</c>), default <c>https://aiplatform.googleapis.com</c>. It receives the access token, so it must be https on a host of <see cref="GoogleMediaHostPolicy.AllowedBaseHosts"/>.</summary>
    public string BaseUrl { get; set; } = "https://aiplatform.googleapis.com";
    /// <summary>Timeout in seconds (parameter <c>TimeoutSeconds</c>). Default 900; positive. It sets the timeout of the shared HTTP client.</summary>
    public int TimeoutSeconds { get; set; } = 900;
    /// <summary>Seconds between Veo operation polls (parameter <c>PollIntervalSeconds</c>). Default 5; positive.</summary>
    public int PollIntervalSeconds { get; set; } = 5;
    /// <summary>Maximum number of Veo operation polls before the call times out (parameter <c>MaxPollAttempts</c>). Default 180; positive.</summary>
    public int MaxPollAttempts { get; set; } = 180;
    /// <summary>Cloud Storage URI (<c>gs://...</c>) where Veo writes its output when the request names none. <see langword="null"/> by default (the video comes back inline); not read from module parameters.</summary>
    public string? OutputStorageUri { get; set; }

    /// <summary>The largest Veo output, in bytes, that is downloaded from Cloud Storage by default (512 MB).</summary>
    public const long DefaultMaxDownloadBytes = 512L * 1024 * 1024;

    /// <summary>Highest <see cref="TimeoutSeconds"/> of the module configuration: one hour.</summary>
    public const int MaxTimeoutSeconds = 3600;

    /// <summary>Highest <see cref="PollIntervalSeconds"/> of the module configuration.</summary>
    public const int MaxPollIntervalSeconds = 60;

    /// <summary>Highest <see cref="MaxPollAttempts"/> of the module configuration.</summary>
    public const int MaxPollAttemptsLimit = 720;

    /// <summary>Highest <see cref="MaxDownloadBytes"/> of the module configuration: 2 GiB.</summary>
    public const long MaxDownloadBytesLimit = 2L * 1024 * 1024 * 1024;

    /// <summary>The largest Veo output, in bytes, that the client downloads from Cloud Storage. An inline video in the operation answer is held to the same size (as base64).</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;

    /// <summary>The largest Imagen answer, in bytes, that the client reads (the images travel inline as base64). Default 100,000,000.</summary>
    public long MaxImageResponseBytes { get; set; } = 100_000_000;
}
