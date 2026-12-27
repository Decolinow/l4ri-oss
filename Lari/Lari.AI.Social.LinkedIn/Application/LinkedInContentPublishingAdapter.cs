using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Application;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Social.LinkedIn.Application;

/// <summary>
/// Publishes text posts, with at most one image, to LinkedIn. It checks the network and the idempotency key, reads the image from storage, then delegates to <see cref="ILinkedInClient"/>; all HTTP behaviour lives in the client.
/// </summary>
/// <param name="client">The LinkedIn API client that performs the publish.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token; without it account routing is not supported.</param>
/// <param name="storageResolver">Optional storage resolver; without it a post with media answers <c>media_not_supported</c>.</param>
public sealed class LinkedInContentPublishingAdapter(
    ILinkedInClient client,
    ISocialAccountCredentialResolver? credentialResolver = null,
    IStorageUsageResolver? storageResolver = null) : IContentPublishingAdapter
{
    /// <summary>The single network <c>linkedin</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "linkedin" };

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>Publishes one post.</summary>
    /// <remarks>
    /// Returns non-retryable failures <c>unsupported_channel</c> for another network and <c>missing_idempotency_key</c> when the content has no usable key.
    /// With media: <c>invalid_asset</c> (more than one file), <c>tenant_required</c>, <c>asset_not_found</c>, <c>image_too_large</c> (over <see cref="LinkedInImage.MaxBytes"/>)
    /// and <c>unsupported_media_type</c> (not a JPEG, PNG or GIF by content). Anything else is the client's result.
    /// </remarks>
    /// <param name="content">The content to publish.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public async Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
    {
        if (!SupportedNetworks.Contains(content.Network))
        {
            return PublishResult.Failure("unsupported_channel", "The LinkedIn adapter only handles the linkedin channel.");
        }

        if (IdempotencyKeyRequirement.Check(content) is { } missingKey)
        {
            return missingKey;
        }

        if (content.MediaStorageKeys.Count == 0 || storageResolver is null)
        {
            return await client.PublishAsync(content, content.IdempotencyKey!, cancellationToken).ConfigureAwait(false);
        }

        if (content.MediaStorageKeys.Count > 1)
        {
            return PublishResult.Failure("invalid_asset", "A LinkedIn post accepts one image.");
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
            return NotFound(key);
        }

        if (info.SizeBytes > LinkedInImage.MaxBytes)
        {
            return TooLarge();
        }

        var stream = await storage.OpenReadAsync(key, cancellationToken).ConfigureAwait(false);
        if (stream is null)
        {
            return NotFound(key);
        }

        await using var _ = stream.ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > LinkedInImage.MaxBytes)
            {
                return TooLarge();
            }

            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        return DetectImageType(bytes) is { } contentType
            ? await client.PublishImageAsync(content, new LinkedInImage(bytes, contentType), content.IdempotencyKey!, cancellationToken).ConfigureAwait(false)
            : PublishResult.Failure("unsupported_media_type", "LinkedIn accepts a JPEG, PNG or GIF image; video and documents are not supported.");
    }

    private static PublishResult NotFound(string key)
        => PublishResult.Failure("asset_not_found", $"No stored object was found for key '{key}'.");

    private static PublishResult TooLarge()
        => PublishResult.Failure("image_too_large", $"The image is larger than {LinkedInImage.MaxBytes / (1024 * 1024)} MB.");

    private static string? DetectImageType(ReadOnlySpan<byte> bytes)
        => bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
            : bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
            : bytes.StartsWith("GIF8"u8) ? "image/gif"
            : null;
}
