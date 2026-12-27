using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Ports;

/// <summary>One public media URL and its media type for an Instagram post or carousel.</summary>
public sealed record InstagramMediaItem(string PublicUrl, bool IsVideo);

/// <summary>
/// Official Instagram Graph API Content Publishing boundary. No browser
/// automation or scraping is used.
/// </summary>
public interface IInstagramClient
{
    /// <summary>Publishes without a cover image.</summary>
    Task<PublishResult> PublishAsync(
        PublishableContent content,
        string mediaUrl,
        bool isVideo,
        string idempotencyKey,
        CancellationToken cancellationToken)
        => PublishAsync(content, mediaUrl, isVideo, idempotencyKey, null, cancellationToken);

    /// <summary>
    /// Publishes with an optional public cover image URL. The cover applies to a video (reel) only and is ignored
    /// for an image.
    /// </summary>
    Task<PublishResult> PublishAsync(
        PublishableContent content,
        string mediaUrl,
        bool isVideo,
        string idempotencyKey,
        string? coverUrl,
        CancellationToken cancellationToken);

    /// <summary>Publishes one media item or an ordered carousel of media items.</summary>
    Task<PublishResult> PublishAsync(
        PublishableContent content,
        IReadOnlyList<InstagramMediaItem> media,
        string idempotencyKey,
        string? coverUrl,
        CancellationToken cancellationToken)
        => media.Count == 1
            ? PublishAsync(content, media[0].PublicUrl, media[0].IsVideo, idempotencyKey, coverUrl, cancellationToken)
            : Task.FromResult(PublishResult.Failure("invalid_asset", "This Instagram client does not support carousel media."));
}
