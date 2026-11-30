namespace Lari.AI.Social.Meta.Configuration;

/// <summary>
/// Settings of the Instagram adapter, bound from <c>Modules:instagram:*</c> with <c>INSTAGRAM_*</c> environment fallbacks (for example <c>INSTAGRAM_ACCESS_TOKEN</c>).
/// The timeout (1 to 3600 s), the poll attempts (1 to 1000) and the poll interval (0 to 3600 s) are range-checked when the options are first used.
/// </summary>
public sealed class InstagramOptions
{
    /// <summary>Base address of the Graph API (default <c>https://graph.facebook.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://graph.facebook.com";
    /// <summary>Graph API version in path form such as <c>v19.0</c> (default <c>v19.0</c>; key <c>ApiVersion</c>; a bare <c>19.0</c> is accepted). An invalid value fails every call with <c>invalid_api_version</c>.</summary>
    public string ApiVersion { get; set; } = "v19.0";
    /// <summary>Host-level Instagram access token (key <c>AccessToken</c>, secret), used when the content selects no social account; empty means not configured.</summary>
    public string AccessToken { get; set; } = string.Empty;
    /// <summary>Numeric Instagram Business or Creator account id to publish to (key <c>IgUserId</c>), used when the content selects no social account; empty means not configured.</summary>
    public string IgUserId { get; set; } = string.Empty;

    /// <summary>Seconds to wait between two checks of a media container's processing status.</summary>
    public int ContainerPollIntervalSeconds { get; set; } = 10;

    /// <summary>How many times the container status is checked before the publish is reported as not ready.</summary>
    public int ContainerPollAttempts { get; set; } = 30;

    /// <summary>Time limit of one Graph API call (container create, status read, publish).</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;
}
