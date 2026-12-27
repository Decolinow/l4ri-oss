using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.Meta.Application;

/// <summary>
/// Bridges a <see cref="PublishableContent"/>'s stored media key to the
/// Instagram Graph API's media-container flow via
/// <see cref="IObjectStorage.TryGetPublicUrlAsync"/> — the bridge
/// <see cref="MetaContentPublishingAdapter"/> deliberately does not build
/// for itself, because Instagram requires a public URL rather than raw
/// bytes, unlike TikTok/YouTube's direct-upload APIs.
/// </summary>
public sealed class InstagramContentPublishingAdapter(
    IInstagramClient client,
    IStorageUsageResolver storageResolver,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingAdapter
{
    /// <summary>How long the signed/presigned media URL needs to stay valid for Instagram to fetch it.</summary>
    private static readonly TimeSpan PublicUrlLifetime = TimeSpan.FromHours(1);

    /// <summary>The single network <c>instagram</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "instagram" };

    private const string StorageUsage = StorageUsages.SocialMedia;

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied, so a selected social account can be resolved to its own token.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>Validates the content, turns each stored media item into a one-hour public URL and hands the ordered list to <see cref="IInstagramClient"/>.</summary>
    /// <remarks>
    /// Checks run in this order and return non-retryable failures with these codes: <c>unsupported_channel</c>, <c>invalid_asset</c> (media count, content type or caption length), <c>tenant_required</c>, <c>missing_idempotency_key</c>,
    /// <c>asset_not_found</c>, <c>invalid_asset</c> (content type is neither JPEG nor video), <c>public_url_unsupported</c> (the tenant's <c>social-media</c> storage cannot produce a public URL, for the media or for the optional video cover
    /// named by the <c>instagram.cover_asset_key</c> metadata).
    /// </remarks>
    /// <param name="content">The content to publish; it must carry one media key or 2–20 carousel media keys.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
    {
        if (!SupportedNetworks.Contains(content.Network))
        {
            return PublishResult.Failure(
                "unsupported_channel", "The Instagram adapter only handles the instagram channel.");
        }

        var assetError = InstagramAssetSpec.Validate(content);
        if (assetError is not null)
        {
            return PublishResult.Failure("invalid_asset", assetError);
        }

        if (string.IsNullOrWhiteSpace(content.TenantId))
        {
            return PublishResult.Failure("tenant_required", "A tenant is required to read stored media.");
        }

        if (string.IsNullOrWhiteSpace(content.IdempotencyKey))
        {
            return PublishResult.Failure(
                "missing_idempotency_key",
                "An idempotency key is required and must be unique per intended post.");
        }

        var storage = await storageResolver.ResolveAsync(StorageUsage, content.TenantId, cancellationToken).ConfigureAwait(false);
        var media = new List<InstagramMediaItem>(content.MediaStorageKeys.Count);
        foreach (var storageKey in content.MediaStorageKeys)
        {
            var stored = await storage.GetInfoAsync(storageKey, cancellationToken).ConfigureAwait(false);
            if (stored is null)
            {
                return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{storageKey}'.");
            }

            var isVideo = InstagramAssetSpec.ClassifyContentType(stored.ContentType);
            if (isVideo is null || (!isVideo.Value && !InstagramAssetSpec.IsSupportedImageContentType(stored.ContentType)))
            {
                return PublishResult.Failure(
                    "invalid_asset", $"The attached asset has content type '{stored.ContentType}'; Instagram requires a JPEG image or a video.");
            }

            var publicUrl = await storage.TryGetPublicUrlAsync(storageKey, PublicUrlLifetime, cancellationToken).ConfigureAwait(false);
            if (publicUrl is null)
            {
                return PublishResult.Failure(
                    "public_url_unsupported",
                    "This tenant's storage provider/configuration cannot produce a public URL for this asset — Instagram publishing requires one.");
            }

            media.Add(new InstagramMediaItem(publicUrl, isVideo.Value));
        }

        string? coverUrl = null;
        var coverKey = PlatformMetadataReader.GetString(content.PlatformMetadata, PlatformMetadataKeys.Instagram.CoverAssetKey);
        if (media.Count == 1 && media[0].IsVideo && coverKey is not null)
        {
            coverUrl = await storage.TryGetPublicUrlAsync(coverKey, PublicUrlLifetime, cancellationToken).ConfigureAwait(false);
            if (coverUrl is null)
            {
                return PublishResult.Failure(
                    "public_url_unsupported",
                    "This tenant's storage provider/configuration cannot produce a public URL for the cover image.");
            }
        }

        return await client.PublishAsync(content, media, content.IdempotencyKey, coverUrl, cancellationToken).ConfigureAwait(false);
    }
}
