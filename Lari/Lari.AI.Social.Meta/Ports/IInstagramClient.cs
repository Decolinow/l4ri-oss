using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Ports;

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
}
