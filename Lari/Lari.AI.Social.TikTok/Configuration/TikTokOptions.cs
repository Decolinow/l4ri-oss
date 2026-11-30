namespace Lari.AI.Social.TikTok.Configuration;

/// <summary>
/// Settings of the TikTok adapter, bound from <c>Modules:tiktok:*</c> with <c>TIKTOK_*</c> environment fallbacks (for example <c>TIKTOK_ACCESS_TOKEN</c>).
/// The chunk size and the two timeouts are range-checked by a validator when the options are first used.
/// </summary>
public sealed class TikTokOptions
{
    /// <summary>Base address of the Content Posting API (default <c>https://open.tiktokapis.com</c>; key <c>ApiBaseUrl</c>).</summary>
    public string ApiBaseUrl { get; set; } = "https://open.tiktokapis.com";
    /// <summary>Host-level OAuth access token with the video publish scope (key <c>AccessToken</c>, secret). Used when the content selects no social account; empty means not configured.</summary>
    public string AccessToken { get; set; } = string.Empty;
    /// <summary>TikTok user open id (key <c>OpenId</c>). Optional and informational: it is declared in the module descriptor and bound from configuration, but no request carries it because the access token identifies the creator.</summary>
    public string OpenId { get; set; } = string.Empty;

    /// <summary>
    /// Publish mode used when the content carries no <c>tiktok.mode</c> metadata: <c>inbox</c> (the creator
    /// finishes the post in the TikTok app) or <c>direct</c>. Content that sets the mode is never affected.
    /// </summary>
    public string DefaultMode { get; set; } = "inbox";

    /// <summary>
    /// Size of each upload chunk, in bytes. TikTok accepts 5 MB to 64 MB per chunk; a video not larger than one
    /// chunk is sent whole, and the last chunk absorbs the remainder (up to 128 MB).
    /// </summary>
    public long ChunkSizeBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// Set to true only when TikTok has confirmed that <c>POST /v2/post/publish/video/init/</c> honours the
    /// <c>Idempotency-Key</c> header. Until then a transport failure after the init request may have been sent is not
    /// retryable, because a retry could open a second publish; a failure that happened before the request left
    /// (name resolution, a refused connection, the TLS handshake) stays retryable either way.
    /// </summary>
    public bool IdempotencyKeyHonoured { get; set; }

    /// <summary>Time limit of one API call that is not a chunk upload (init, creator info, status), in seconds.</summary>
    public int RequestTimeoutSeconds { get; set; } = 15;

    /// <summary>Time limit of one chunk upload <c>PUT</c>, in seconds.</summary>
    public int UploadTimeoutSeconds { get; set; } = 300;
}
