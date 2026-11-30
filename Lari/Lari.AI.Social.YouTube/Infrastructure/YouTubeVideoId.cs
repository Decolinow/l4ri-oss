using System.Text.RegularExpressions;

namespace Lari.AI.Social.YouTube.Infrastructure;

/// <summary>The stable error codes of the YouTube adapter that are not a bare HTTP status.</summary>
public static class YouTubeErrorCodes
{
    /// <summary>The upload did not complete after the video was sent, so YouTube may have created it. Not retryable.</summary>
    public const string OutcomeUnknown = "youtube_outcome_unknown";

    /// <summary>The video id is not a YouTube video id, so it is not placed in a request.</summary>
    public const string InvalidVideoId = "invalid_video_id";

    /// <summary>The configured API base address is not an absolute https URL without user info, so no token is sent.</summary>
    public const string InvalidConfiguration = "invalid_configuration";

    /// <summary>The token was rejected (HTTP 401): it is expired or revoked. Not retryable until the host refreshes it.</summary>
    public const string Unauthorized = "youtube_unauthorized";

    /// <summary>The daily Data API quota is used up (<c>quotaExceeded</c>). Not retryable until the quota resets.</summary>
    public const string QuotaExceeded = "youtube_quota_exceeded";

    /// <summary>A short-term rate limit (<c>rateLimitExceeded</c>). Retryable after a delay.</summary>
    public const string RateLimited = "youtube_rate_limited";

    /// <summary>The token lacks the scope the call needs (<c>insufficientPermissions</c>). Not retryable; the host must reauthorize.</summary>
    public const string InsufficientScope = "youtube_insufficient_scope";

    /// <summary>The caller may not do this to this video (<c>forbidden</c>), for example it belongs to another channel.</summary>
    public const string Forbidden = "youtube_forbidden";
}

/// <summary>Strict validation of a YouTube video id (eleven URL-safe characters) before it is placed in a request.</summary>
internal static partial class YouTubeVideoId
{
    public static bool IsValid(string? id) => id is not null && Pattern().IsMatch(id);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}\z")]
    private static partial Regex Pattern();
}
