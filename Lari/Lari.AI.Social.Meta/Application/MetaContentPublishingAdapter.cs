using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// Facebook Page publishing. Validates the <c>facebook.*</c> metadata first (an invalid value fails before any storage or
/// network call), then, for a photo, bridges the single stored image to a public URL through the tenant's
/// <c>social-media</c> storage (the same rule as the Instagram adapter) and hands it to <see cref="IMetaGraphClient"/>.
/// Text and link posts carry no media. Without <paramref name="storageResolver"/> only media-less posts can be published.
/// </summary>
public sealed class MetaContentPublishingAdapter(
    IMetaGraphClient client,
    ISocialAccountCredentialResolver? credentialResolver = null,
    IStorageUsageResolver? storageResolver = null) : IContentPublishingAdapter
{
    /// <summary>How long the signed media URL needs to stay valid for Facebook to fetch it.</summary>
    private static readonly TimeSpan PublicUrlLifetime = TimeSpan.FromHours(1);

    private const string StorageUsage = StorageUsages.SocialMedia;

    /// <summary>The single network <c>facebook</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "facebook" };

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied, so a selected social account can be resolved to its own token.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>Validates the <c>facebook.*</c> metadata and the idempotency key, resolves the media for photo, Reel and video posts, and delegates to <see cref="IMetaGraphClient"/>.</summary>
    /// <remarks>
    /// Non-retryable failures: <c>unsupported_channel</c>, the metadata validator's issue code, <c>missing_idempotency_key</c>, and for photo, Reel and video posts <c>invalid_asset</c> (not exactly one asset, or the wrong content type for the format),
    /// <c>tenant_required</c>, <c>storage_not_configured</c> (no storage resolver) and <c>asset_not_found</c>. A storage that cannot produce a public URL is not an error here; the client decides by <c>PhotoUploadMode</c>.
    /// </remarks>
    /// <param name="content">The content to publish.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
    {
        if (!SupportedNetworks.Contains(content.Network))
        {
            return PublishResult.Failure(
                "unsupported_channel", "The Meta adapter only handles the facebook channel.");
        }

        var validation = FacebookMetadataValidator.Instance.Validate(content.PlatformMetadata);
        if (validation.First is { } issue)
        {
            return PublishResult.Failure(issue.Code, issue.Message);
        }

        if (IdempotencyKeyRequirement.Check(content) is { } missingKey)
        {
            return missingKey;
        }

        var idempotencyKey = content.IdempotencyKey!;
        var format = FacebookPublishMetadata.Read(content.PlatformMetadata).Format;
        if (format is not (PlatformMetadataKeys.Facebook.FormatPhoto or PlatformMetadataKeys.Facebook.FormatReel or PlatformMetadataKeys.Facebook.FormatVideo))
        {
            return await client.PublishAsync(content, idempotencyKey, null, cancellationToken).ConfigureAwait(false);
        }

        var (media, failure) = await ResolveMediaAsync(content, format, cancellationToken).ConfigureAwait(false);
        return failure ?? await client.PublishAsync(content, idempotencyKey, media, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(FacebookMedia? Media, PublishResult? Failure)> ResolveMediaAsync(
        PublishableContent content, string format, CancellationToken cancellationToken)
    {
        var wantsVideo = format is PlatformMetadataKeys.Facebook.FormatReel or PlatformMetadataKeys.Facebook.FormatVideo;
        var noun = wantsVideo ? "video" : "image";
        if (content.MediaStorageKeys.Count != 1)
        {
            return (null, PublishResult.Failure(
                "invalid_asset",
                $"A Facebook {format} post requires exactly one {noun}; {content.MediaStorageKeys.Count} were provided."));
        }

        if (string.IsNullOrWhiteSpace(content.TenantId))
        {
            return (null, PublishResult.Failure("tenant_required", "A tenant is required to read stored media."));
        }

        if (storageResolver is null)
        {
            return (null, PublishResult.Failure(
                "storage_not_configured", "Publishing media to Facebook requires a storage usage resolver."));
        }

        var storage = await storageResolver.ResolveAsync(StorageUsage, content.TenantId, cancellationToken).ConfigureAwait(false);
        var storageKey = content.MediaStorageKeys[0];
        var stored = await storage.GetInfoAsync(storageKey, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return (null, PublishResult.Failure("asset_not_found", $"No stored object was found for key '{storageKey}'."));
        }

        var isVideo = InstagramAssetSpec.ClassifyContentType(stored.ContentType);
        if (isVideo != wantsVideo)
        {
            return (null, PublishResult.Failure(
                "invalid_asset",
                $"The attached asset has content type '{stored.ContentType}'; a Facebook {format} post requires {(isVideo is null ? "an image or a video" : "a " + noun)}."));
        }

        // A missing public URL is not an error here: the client uploads the photo as multipart (PhotoUploadMode Auto or
        // Binary) or fails with public_url_unsupported (Url mode), depending on MetaOptions.PhotoUploadMode.
        var publicUrl = await storage.TryGetPublicUrlAsync(storageKey, PublicUrlLifetime, cancellationToken).ConfigureAwait(false);

        return (new FacebookMedia(
            storageKey,
            stored.ContentType,
            stored.SizeBytes,
            publicUrl,
            token => storage.OpenReadAsync(storageKey, token)), null);
    }
}
