using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Meta.Ports;

/// <summary>Official Meta Graph API boundary. No browser automation or scraping is used.</summary>
public interface IMetaGraphClient
{
    /// <summary>
    /// Publishes content that carries no media: a text post, or a link post (<c>facebook.format = link</c>). A request
    /// whose format needs media fails, because the media has to be resolved by the publishing adapter first.
    /// </summary>
    Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Publishes content routed by <c>facebook.format</c>. <paramref name="media"/> is the single stored asset the
    /// adapter resolved for a photo or a Reel, or null for a post without media. The default implementation only
    /// serves the media-less case and rejects media explicitly, so an older client never drops it silently.
    /// </summary>
    Task<PublishResult> PublishAsync(
        PublishableContent content,
        string idempotencyKey,
        FacebookMedia? media,
        CancellationToken cancellationToken)
        => media is null
            ? PublishAsync(content, idempotencyKey, cancellationToken)
            : Task.FromResult(PublishResult.Failure(
                "media_not_supported", "This Meta client cannot publish media."));
}

/// <summary>
/// The stored asset of a photo or Reel post, resolved by <c>MetaContentPublishingAdapter</c> from the tenant's storage.
/// </summary>
/// <param name="StorageKey">The storage key of the asset.</param>
/// <param name="ContentType">The stored content type, for example <c>image/jpeg</c> or <c>video/mp4</c>.</param>
/// <param name="SizeBytes">The stored size in bytes.</param>
/// <param name="PublicUrl">A time-limited public URL, or null when the storage cannot produce one.</param>
/// <param name="OpenRead">Opens the content for reading, or returns null when the object is gone. The caller disposes the stream.</param>
public sealed record FacebookMedia(
    string StorageKey,
    string ContentType,
    long SizeBytes,
    string? PublicUrl,
    Func<CancellationToken, Task<Stream?>> OpenRead);
