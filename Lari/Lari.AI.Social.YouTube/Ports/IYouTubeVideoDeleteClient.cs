namespace Lari.AI.Social.YouTube.Ports;

/// <summary>
/// Official YouTube Data API v3 boundary for removing a video the connected channel owns
/// (<c>videos.delete</c>, 50 quota units per call). The call needs an OAuth token with the
/// <c>youtube.force-ssl</c> (or <c>youtube</c>) scope; the <c>youtube.upload</c> scope alone is not enough.
/// </summary>
public interface IYouTubeVideoDeleteClient
{
    /// <summary>
    /// Deletes the video. <c>DELETE</c> is idempotent, so a repeated call is always safe: a video that no longer exists
    /// is reported as <see cref="YouTubeVideoDeleteStatus.AlreadyGone"/>, a success as
    /// <see cref="YouTubeVideoDeleteStatus.Deleted"/>, and anything else as <see cref="YouTubeVideoDeleteStatus.Failed"/>
    /// with a stable error code. A caller cancellation surfaces as <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<YouTubeVideoDeleteResult> DeleteVideoAsync(
        YouTubeVideoDeleteRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// What to delete and under which account. When <see cref="PlatformMetadata"/> carries a selected channel account
/// (<c>socialAccountId</c>) the token comes from the account credential resolver for <see cref="TenantId"/>;
/// otherwise the host token of <c>YouTubeOptions</c> is used.
/// </summary>
public sealed record YouTubeVideoDeleteRequest(
    string VideoId,
    string? TenantId = null,
    IReadOnlyDictionary<string, string>? PlatformMetadata = null);

/// <summary>Outcome class of a delete.</summary>
public enum YouTubeVideoDeleteStatus
{
    /// <summary>YouTube answered 204: the video was removed by this call.</summary>
    Deleted,

    /// <summary>YouTube answered <c>videoNotFound</c>: the video does not exist (any more). The desired end state holds.</summary>
    AlreadyGone,

    /// <summary>The video was not confirmed removed; see <see cref="YouTubeVideoDeleteResult.ErrorCode"/>.</summary>
    Failed
}

/// <summary>Result of <see cref="IYouTubeVideoDeleteClient.DeleteVideoAsync"/>.</summary>
public sealed record YouTubeVideoDeleteResult(
    YouTubeVideoDeleteStatus Status,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    bool Retryable = false)
{
    /// <summary>True when the video is gone: deleted now or already absent.</summary>
    public bool IsGone => Status is YouTubeVideoDeleteStatus.Deleted or YouTubeVideoDeleteStatus.AlreadyGone;

    /// <summary>Creates a result for a video removed by this call.</summary>
    public static YouTubeVideoDeleteResult Deleted() => new(YouTubeVideoDeleteStatus.Deleted);

    /// <summary>Creates a result for a video that did not exist any more.</summary>
    public static YouTubeVideoDeleteResult AlreadyGone() => new(YouTubeVideoDeleteStatus.AlreadyGone);

    /// <summary>Creates a failed result.</summary>
    /// <param name="errorCode">Stable failure code.</param>
    /// <param name="errorDescription">Text without credentials.</param>
    /// <param name="retryable">True when repeating the delete may succeed.</param>
    public static YouTubeVideoDeleteResult Failure(string errorCode, string errorDescription, bool retryable = false)
        => new(YouTubeVideoDeleteStatus.Failed, errorCode, errorDescription, retryable);
}
