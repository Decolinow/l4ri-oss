namespace Lari.AI.Providers.Runway.Configuration;

/// <summary>Settings of the <c>runway-media</c> module (Runway video generation).</summary>
public sealed class RunwayOptions
{
    /// <summary>Default <see cref="BaseUrl"/>: <c>https://api.dev.runwayml.com</c>.</summary>
    public const string DefaultBaseUrl = "https://api.dev.runwayml.com";
    /// <summary>Default <see cref="Model"/>: <c>gen4.5</c>.</summary>
    public const string DefaultModel = "gen4.5";
    /// <summary>Default <see cref="ApiVersion"/>: <c>2024-11-06</c>.</summary>
    public const string DefaultApiVersion = "2024-11-06";
    /// <summary>Default <see cref="MaxDownloadBytes"/>: 512 MiB (536,870,912 bytes).</summary>
    public const long DefaultMaxDownloadBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Hosts the generated output may be downloaded from. An entry matches the host itself and any
    /// of its subdomains. Output URLs on other hosts are refused and never receive credentials.
    /// <para>
    /// <c>dnznrvs05pmza.cloudfront.net</c> is the output host shown in Runway's API Output Formats
    /// page (https://docs.dev.runwayml.com/assets/outputs/). That page also states that output URLs
    /// expire within 24-48 hours. <c>runwayml.com</c> is retained from the previous list; the page
    /// does not name it as an output host, so it is not verified as one.
    /// </para>
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultDownloadHostAllowlist =
        ["runwayml.com", "dnznrvs05pmza.cloudfront.net"];

    /// <summary>Hosts the API base URL may use (exact name or subdomain); host policy, never tenant-widenable.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedBaseHosts = ["api.dev.runwayml.com"];

    /// <summary>API key sent as a bearer token; required (the module parameter is a secret). Read from <c>Modules:runway-media:ApiKey</c> or <c>RUNWAYML_API_SECRET</c> in host configuration.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>Base URL of the Runway API; the endpoint paths are appended to it. Default <see cref="DefaultBaseUrl"/>. It receives the API key, so it must be an absolute https URL on a host of <see cref="AllowedBaseHosts"/>; this is checked when a tenant client is created.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Video model sent as <c>model</c> with every task, and reported in the handle and the result. Default <see cref="DefaultModel"/>.</summary>
    public string Model { get; set; } = DefaultModel;
    /// <summary>Value of the <c>X-Runway-Version</c> header, a date as <c>YYYY-MM-DD</c>. Default <see cref="DefaultApiVersion"/>.</summary>
    public string ApiVersion { get; set; } = DefaultApiVersion;
    /// <summary>Timeout in seconds of one client call: for the synchronous calls that spans task creation and polling (the download has its own, <see cref="DownloadTimeoutSeconds"/>); for each submit, status or result call it spans the request to Runway. Default 900; the factory accepts positive values only.</summary>
    public int TimeoutSeconds { get; set; } = 900;
    /// <summary>Timeout in seconds of the download of the finished video, apart from <see cref="TimeoutSeconds"/> so a long render does not leave the download without time. Default 300; the factory accepts positive values only.</summary>
    public int DownloadTimeoutSeconds { get; set; } = 300;
    /// <summary>Seconds between two task polls of the synchronous calls; at least 1 is used. Default 5; the factory accepts positive values only.</summary>
    public int PollIntervalSeconds { get; set; } = 5;
    /// <summary>Largest number of task polls of the synchronous calls before a <see cref="TimeoutException"/>. Default 180, which is 15 minutes at the default interval; at least 1 is used.</summary>
    public int MaxPollAttempts { get; set; } = 180;
    /// <summary>Hosts the output may be downloaded from; see <see cref="DefaultDownloadHostAllowlist"/>. The host operator list is set in <c>Lari:Providers:Runway:DownloadHostAllowlist</c> and a tenant value can only narrow it.</summary>
    public IReadOnlyList<string> DownloadHostAllowlist { get; set; } = DefaultDownloadHostAllowlist;

    /// <summary>
    /// Hosts the <see cref="BaseUrl"/> of a tenant client may use (exact name or subdomain), read from
    /// <c>Lari:Providers:Runway:AllowedBaseHosts</c>. The tenant cannot widen it; a value outside it is rejected when the
    /// client is created.
    /// </summary>
    public IReadOnlyList<string> AllowedBaseHosts { get; set; } = DefaultAllowedBaseHosts;
    /// <summary>Largest generated video downloaded, in bytes. Default <see cref="DefaultMaxDownloadBytes"/>. The host ceiling is <c>Lari:Providers:Runway:MaxDownloadBytes</c>; a tenant value can only lower it.</summary>
    public long MaxDownloadBytes { get; set; } = DefaultMaxDownloadBytes;
}
