using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.YouTube.Application;

/// <summary>
/// Bridges a <see cref="PublishableContent"/>'s stored media key to the
/// YouTube Data API's resumable upload flow via <see cref="IObjectStorage"/>,
/// the same shape as <c>TikTokContentPublishingAdapter</c>.
/// </summary>
public sealed class YouTubeContentPublishingAdapter(
    IYouTubeUploadClient client,
    IStorageUsageResolver storageResolver,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingAdapter
{
    private const string StorageUsage = StorageUsages.SocialMedia;

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied, so a selected social account can be resolved to its own token.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>The single network <c>youtube</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "youtube" };

    /// <summary>Validates the content, opens the stored video and hands it to <see cref="IYouTubeUploadClient"/>.</summary>
    /// <remarks>
    /// Checks run in this order and return non-retryable failures with these codes: <c>unsupported_channel</c>, <c>invalid_asset</c> (media count, description length), <c>tenant_required</c>,
    /// <c>missing_idempotency_key</c>, <c>asset_not_found</c> (no stored object), <c>invalid_asset</c> (not a <c>video/</c> content type). The video is read from the tenant's
    /// <c>social-media</c> storage as a stream whose length and content type come from the stored object's info.
    /// </remarks>
    /// <param name="content">The content to publish; it must carry exactly one media storage key.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
    {
        if (!SupportedNetworks.Contains(content.Network))
        {
            return PublishResult.Failure(
                "unsupported_channel", "The YouTube adapter only handles the youtube channel.");
        }

        var assetError = YouTubeAssetSpec.Validate(content);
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
        var storageKey = content.MediaStorageKeys[0];
        var info = await storage.GetInfoAsync(storageKey, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{storageKey}'.");
        }

        var contentTypeError = YouTubeAssetSpec.ValidateContentType(info.ContentType);
        if (contentTypeError is not null)
        {
            return PublishResult.Failure("invalid_asset", contentTypeError);
        }

        var video = await storage.OpenReadAsync(storageKey, cancellationToken).ConfigureAwait(false);
        if (video is null)
        {
            return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{storageKey}'.");
        }

        await using var _ = video.ConfigureAwait(false);
        return await client.UploadVideoAsync(
            content,
            video,
            info.SizeBytes,
            info.ContentType,
            content.IdempotencyKey,
            cancellationToken).ConfigureAwait(false);
    }
}
