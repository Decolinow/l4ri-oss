namespace Lari.AI.Social.LinkedIn.Configuration;

/// <summary>Settings of the LinkedIn adapter, bound from <c>Modules:linkedin:*</c> with <c>LINKEDIN_*</c> environment fallbacks (for example <c>LINKEDIN_ACCESS_TOKEN</c>); the timeout is range-checked when the options are first used.</summary>
public sealed class LinkedInOptions
{
    /// <summary>Base address of the LinkedIn API (default <c>https://api.linkedin.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://api.linkedin.com";
    /// <summary>Value of the <c>LinkedIn-Version</c> header as <c>YYYYMM</c> (default <c>202401</c>; key <c>ApiVersion</c>).</summary>
    public string ApiVersion { get; set; } = "202401";
    /// <summary>Host-level OAuth access token (key <c>AccessToken</c>, secret), used when the content selects no social account; <c>null</c> or blank means not configured.</summary>
    public string? AccessToken { get; set; }
    /// <summary>URN of the organization or person that authors the posts (key <c>AuthorUrn</c>), used when the content selects no social account; <c>null</c> or blank means not configured.</summary>
    public string? AuthorUrn { get; set; }

    /// <summary>Time limit of one LinkedIn API call.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;
}
