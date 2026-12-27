using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Threads.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.Threads.Application;

/// <summary>Publishes text, or text with one image, to Threads. Threads fetches the image, so storage must give it a public URL.</summary>
/// <param name="client">The Threads API client.</param>
/// <param name="storageResolver">Optional storage resolver; without it a post with media answers <c>media_not_supported</c>.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token.</param>
public sealed class ThreadsContentPublishingAdapter(
    IThreadsClient client,
    IStorageUsageResolver? storageResolver = null,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingAdapter
{
    /// <summary>Longest text of a Threads post.</summary>
    public const int MaxTextLength = 500;

    /// <summary>Largest image file Threads accepts.</summary>
    public const long MaxImageBytes = 8 * 1024 * 1024;

    private static readonly TimeSpan PublicUrlLifetime = TimeSpan.FromHours(1);

    /// <summary>The single network <c>threads</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "threads" };

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>Validates the content, turns the stored image into a one-hour public URL and hands it to the client.</summary>
    /// <remarks>
    /// Non-retryable failures: <c>unsupported_channel</c>, <c>missing_idempotency_key</c>, <c>empty_caption</c> (no text and no image), <c>caption_too_long</c>,
    /// <c>invalid_asset</c> (more than one file), <c>media_not_supported</c>, <c>tenant_required</c>, <c>asset_not_found</c>, <c>unsupported_media_type</c> (not JPEG or PNG),
    /// <c>image_too_large</c> and <c>public_url_unsupported</c>.
    /// </remarks>
    /// <param name="content">The content to publish.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
    {
        if (!SupportedNetworks.Contains(content.Network))
        {
            return PublishResult.Failure("unsupported_channel", "The Threads adapter only handles the threads channel.");
        }

        if (IdempotencyKeyRequirement.Check(content) is { } missingKey)
        {
            return missingKey;
        }

        if (content.MediaStorageKeys.Count == 0 && string.IsNullOrWhiteSpace(content.Caption))
        {
            return PublishResult.Failure("empty_caption", "A Threads post needs text or an image.");
        }

        if (content.Caption.EnumerateRunes().Count() > MaxTextLength)
        {
            return PublishResult.Failure("caption_too_long", $"A Threads post accepts at most {MaxTextLength} characters.");
        }

        if (content.MediaStorageKeys.Count == 0)
        {
            return await client.PublishAsync(content, null, content.IdempotencyKey!, cancellationToken).ConfigureAwait(false);
        }

        if (content.MediaStorageKeys.Count > 1)
        {
            return PublishResult.Failure("invalid_asset", "A Threads post accepts one image here.");
        }

        if (storageResolver is null)
        {
            return PublishResult.Failure("media_not_supported", "No storage is configured to serve the image.");
        }

        if (string.IsNullOrWhiteSpace(content.TenantId))
        {
            return PublishResult.Failure("tenant_required", "A tenant is required to read stored media.");
        }

        var storage = await storageResolver.ResolveAsync(StorageUsages.SocialMedia, content.TenantId, cancellationToken).ConfigureAwait(false);
        var key = content.MediaStorageKeys[0];
        var info = await storage.GetInfoAsync(key, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return PublishResult.Failure("asset_not_found", $"No stored object was found for key '{key}'.");
        }

        if (!string.Equals(info.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(info.ContentType, "image/png", StringComparison.OrdinalIgnoreCase))
        {
            return PublishResult.Failure("unsupported_media_type", "Threads accepts a JPEG or PNG image here; video is not supported.");
        }

        if (info.SizeBytes > MaxImageBytes)
        {
            return PublishResult.Failure("image_too_large", $"The image is larger than {MaxImageBytes / (1024 * 1024)} MB.");
        }

        var url = await storage.TryGetPublicUrlAsync(key, PublicUrlLifetime, cancellationToken).ConfigureAwait(false);
        return url is null
            ? PublishResult.Failure("public_url_unsupported", "The configured storage cannot give Threads a public address for the image.")
            : await client.PublishAsync(content, url, content.IdempotencyKey!, cancellationToken).ConfigureAwait(false);
    }
}
