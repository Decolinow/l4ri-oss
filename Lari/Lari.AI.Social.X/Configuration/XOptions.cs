namespace Lari.AI.Social.X.Configuration;

/// <summary>Settings of the X adapter, bound from <c>Modules:x:*</c> with <c>X_*</c> environment fallbacks (for example <c>X_BEARER_TOKEN</c>); the timeout is range-checked when the options are first used.</summary>
public sealed class XOptions
{
    /// <summary>Base address of the X API (default <c>https://api.x.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.x.com";
    /// <summary>Host-level bearer token (key <c>BearerToken</c>, secret), used when the content selects no social account; <c>null</c> or blank means not configured.</summary>
    public string? BearerToken { get; set; }

    /// <summary>Time limit of one X API call.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;
}
