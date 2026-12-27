namespace Lari.AI.Social.Meta.Configuration;

/// <summary>How a Facebook photo reaches Facebook.</summary>
public enum FacebookPhotoUploadMode
{
    /// <summary>
    /// The default: Facebook fetches the public <c>url</c> whenever the storage returns one (the request is unchanged),
    /// and the bytes are uploaded as multipart only when the storage returns no public URL.
    /// </summary>
    Auto,

    /// <summary>Only the public URL is used; a storage without one fails with <c>public_url_unsupported</c>.</summary>
    Url,

    /// <summary>The bytes are always uploaded as multipart, even when a public URL exists.</summary>
    Binary,
}

/// <summary>
/// Settings of the Facebook Page adapter, bound from <c>Modules:meta:*</c> with <c>META_*</c> environment fallbacks (for example <c>META_ACCESS_TOKEN</c>).
/// The timeouts (1 to 3600 s), the photo size cap (1 byte to 1 GiB), the Reel session lifetime (1 to 168 h), the Reel poll attempts (1 to 1000) and the Reel poll interval (0 to 3600 s) are range-checked when the options are first used.
/// </summary>
public sealed class MetaOptions
{
    /// <summary>
    /// Graph API version used when <see cref="ApiVersion"/> is not configured. The current examples in Meta's Page
    /// documentation use this version; it has not been validated against a live Page yet, which is why
    /// <see cref="ApiVersion"/> stays configurable (<c>Modules:meta:ApiVersion</c> or <c>META_API_VERSION</c>).
    /// </summary>
    public const string DefaultApiVersion = "v27.0";

    /// <summary>Base address of the Graph API (default <c>https://graph.facebook.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://graph.facebook.com";

    /// <summary>Graph API version, written <c>v27.0</c> (a bare <c>27.0</c> is accepted). An invalid value fails every call with <c>invalid_api_version</c>.</summary>
    public string ApiVersion { get; set; } = DefaultApiVersion;
    /// <summary>Host-level Page access token (key <c>AccessToken</c>, secret), used when the content selects no social account; empty means not configured.</summary>
    public string AccessToken { get; set; } = string.Empty;
    /// <summary>Id of the Facebook Page to publish to (key <c>PageId</c>), used when the content selects no social account; empty means not configured.</summary>
    public string PageId { get; set; } = string.Empty;

    /// <summary>Base URL of the Reel upload host, used when <c>start</c> returns no usable <c>upload_url</c>.</summary>
    public string ReelUploadBaseUrl { get; set; } = "https://rupload.facebook.com";

    /// <summary>
    /// When true and the storage can produce a public URL, the Reel is uploaded by asking Facebook to fetch it
    /// (<c>file_url</c>) instead of streaming the bytes. Facebook must be able to reach the host and its
    /// <c>fbcdn</c> URLs are rejected, so the default is the binary upload.
    /// </summary>
    public bool ReelUploadViaFileUrl { get; set; }

    /// <summary>How many times the Reel <c>status</c> is read before the publish is reported as not ready.</summary>
    public int ReelPollAttempts { get; set; } = 30;

    /// <summary>Seconds to wait between two reads of the Reel <c>status</c>.</summary>
    public int ReelPollIntervalSeconds { get; set; } = 10;

    /// <summary>Time limit of one Graph API call (everything except the Reel binary upload).</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>Time limit of the Reel binary upload.</summary>
    public int ReelUploadTimeoutSeconds { get; set; } = 600;

    /// <summary>How a photo reaches Facebook: <see cref="FacebookPhotoUploadMode.Auto"/> (default), <c>Url</c> or <c>Binary</c>.</summary>
    public FacebookPhotoUploadMode PhotoUploadMode { get; set; } = FacebookPhotoUploadMode.Auto;

    /// <summary>
    /// Host-side safety cap on the size of a photo uploaded as binary, checked against the stored size before the stream is
    /// opened (<c>asset_too_large</c>). It is a bounded default chosen here and is <b>not</b> a Meta limit; Meta's real
    /// limit is to be recorded from the live run.
    /// </summary>
    public long MaxPhotoUploadBytes { get; set; } = 20L * 1024 * 1024;

    /// <summary>Time limit of the photo binary upload.</summary>
    public int PhotoUploadTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// When true and the storage can produce a public URL, a <c>video</c> post asks Facebook to fetch it (<c>file_url</c>) instead
    /// of streaming the bytes as multipart. The default is the binary upload, like the Reel.
    /// </summary>
    public bool VideoUploadViaFileUrl { get; set; }

    /// <summary>
    /// Host-side safety cap on the size of a <c>video</c> uploaded as binary in one request, checked against the stored size before
    /// the stream is opened (<c>asset_too_large</c>). A bounded default (1 GiB, the ceiling of the validator), not a confirmed Meta limit.
    /// </summary>
    public long MaxVideoUploadBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>Time limit of the <c>video</c> binary upload.</summary>
    public int VideoUploadTimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Hours the Reel upload session (the <c>video_id</c>) is remembered for a retry. The real lifetime of an upload
    /// session is not documented in the sources read; an expired session is reported by <c>status</c> and is
    /// then discarded.
    /// </summary>
    public int ReelSessionLifetimeHours { get; set; } = 23;
}
