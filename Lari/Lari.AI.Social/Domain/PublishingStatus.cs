namespace Lari.AI.Social.Domain;

/// <summary>Status of a previously accepted publish as reported by the platform.</summary>
public enum PublishingRemoteStatus
{
    /// <summary>The status could not be determined (no adapter, no credential, or an unreadable answer); callers must not treat it as a failure.</summary>
    Unknown,
    /// <summary>The platform is still processing the post.</summary>
    Processing,
    /// <summary>The post is live.</summary>
    Published,
    /// <summary>The platform reports that publishing failed.</summary>
    Failed,
    /// <summary>The platform has no post with the given id.</summary>
    NotFound
}

/// <summary>
/// Input used to reconcile a previously accepted provider publish. <see cref="TenantId"/> is the only source of the tenant
/// for a social-account credential lookup; a <c>tenantId</c> key in <see cref="PlatformMetadata"/> is caller data and is ignored.
/// </summary>
public sealed record PublishingStatusRequest(
    string Network,
    string ExternalPostId,
    IReadOnlyDictionary<string, string>? PlatformMetadata = null,
    string? TenantId = null);

/// <summary>
/// Latest remote status observed for a previously accepted publish. <see cref="PermalinkUrl"/> is the public address of
/// the post when the platform returns it (or it can be built from the post id); it stays <c>null</c> when it does not.
/// </summary>
public sealed record PublishingStatusSnapshot(
    PublishingRemoteStatus Status,
    DateTimeOffset ObservedAt,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    string? PermalinkUrl = null)
{
    /// <summary>Creates an <see cref="PublishingRemoteStatus.Unknown"/> snapshot observed now.</summary>
    /// <param name="errorCode">Optional code explaining why the status is unknown.</param>
    /// <param name="errorDescription">Optional text explaining why the status is unknown.</param>
    /// <returns>The snapshot.</returns>
    public static PublishingStatusSnapshot Unknown(
        string? errorCode = null,
        string? errorDescription = null)
        => new(PublishingRemoteStatus.Unknown, DateTimeOffset.UtcNow, errorCode, errorDescription);
}
