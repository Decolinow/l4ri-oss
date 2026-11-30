namespace Lari.AI.Social.YouTube.Configuration;

/// <summary>
/// Settings of the YouTube adapter, bound from <c>Modules:youtube:*</c> with <c>YOUTUBE_*</c> environment fallbacks (for example <c>YOUTUBE_ACCESS_TOKEN</c>).
/// The two timeouts are range-checked (1 to 3600 seconds) when the options are first used.
/// </summary>
public sealed class YouTubeOptions
{
    /// <summary>Base address of the YouTube Data API (default <c>https://www.googleapis.com</c>; key <c>ApiBaseUrl</c>). The delete client requires an absolute https address without user info.</summary>
    public string ApiBaseUrl { get; set; } = "https://www.googleapis.com";
    /// <summary>Host-level OAuth access token (key <c>AccessToken</c>, secret), used when the content selects no social account; empty means not configured. Uploading needs the <c>youtube.upload</c> scope, deleting a broader one.</summary>
    public string AccessToken { get; set; } = string.Empty;
    /// <summary>Privacy status of uploaded videos when the content sets none: <c>private</c>, <c>unlisted</c> or <c>public</c> (default <c>private</c>; key <c>PrivacyStatus</c>). The value is sent as given and is not validated here.</summary>
    public string PrivacyStatus { get; set; } = "private";

    /// <summary>Time limit of one API call that is not the video upload (opening the upload session, a status read).</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>Time limit of the video upload (the single <c>PUT</c> that streams the file).</summary>
    public int UploadTimeoutSeconds { get; set; } = 300;
}
