using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.UserMedia.Ports;

/// <summary>Why an <see cref="IImageSourceResolver"/> did or did not return an image.</summary>
public enum ImageSourceStatus
{
    /// <summary>The image was found and the caller may see it.</summary>
    Found,

    /// <summary>There is no such image for this tenant.</summary>
    NotFound,

    /// <summary>The image exists but the caller may not see it (another brand, another user, a sensitivity guard). It is reported to the agent exactly like <see cref="NotFound"/>.</summary>
    Forbidden,

    /// <summary>The image is larger than <see cref="ImageSourceRequest.MaxBytes"/>.</summary>
    TooLarge,

    /// <summary>The image cannot be read now.</summary>
    Unavailable
}

/// <summary>What a resolver is asked for: one host image id, and who is asking.</summary>
/// <param name="TenantId">The tenant of the run. A resolver must never return bytes that belong to another tenant.</param>
/// <param name="UserId">The signed-in user of the run.</param>
/// <param name="RunId">The run that makes the call.</param>
/// <param name="ReferenceId">The id after the scheme prefix: for <c>brand-asset:abc</c> handled by the scheme <c>brand-asset</c> it is <c>abc</c>.</param>
/// <param name="MaxBytes">The largest image the caller will accept, in bytes.</param>
public sealed record ImageSourceRequest(string TenantId, string UserId, AgentRunId RunId, string ReferenceId, long MaxBytes)
{
    /// <summary>The agent of the run.</summary>
    public string? AgentId { get; init; }

    /// <summary>The brand the run is pinned to by the host, or <c>null</c>. A resolver of brand assets must refuse an asset of another brand.</summary>
    public string? BrandId { get; init; }

    /// <summary>The channel of <see cref="BrandId"/> the run is pinned to, or <c>null</c>.</summary>
    public string? ChannelId { get; init; }
}

/// <summary>The outcome of one resolution.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="Data">The image bytes when <paramref name="Status"/> is <see cref="ImageSourceStatus.Found"/>.</param>
/// <param name="ContentType">The media type of the bytes (JPEG, PNG, WebP or GIF).</param>
/// <param name="Label">A short default label for the image (for example <c>reference</c>), used when the caller gives none.</param>
public sealed record ImageSourceResult(
    ImageSourceStatus Status, ReadOnlyMemory<byte> Data = default, string? ContentType = null, string? Label = null)
{
    /// <summary>The image was found.</summary>
    public static ImageSourceResult Found(ReadOnlyMemory<byte> data, string contentType, string? label = null)
        => new(ImageSourceStatus.Found, data, contentType, label);

    /// <summary>There is no such image.</summary>
    public static ImageSourceResult NotFound { get; } = new(ImageSourceStatus.NotFound);

    /// <summary>The caller may not see the image.</summary>
    public static ImageSourceResult Forbidden { get; } = new(ImageSourceStatus.Forbidden);

    /// <summary>The image is too large.</summary>
    public static ImageSourceResult TooLarge { get; } = new(ImageSourceStatus.TooLarge);

    /// <summary>The image cannot be read now.</summary>
    public static ImageSourceResult Unavailable { get; } = new(ImageSourceStatus.Unavailable);
}

/// <summary>
/// Extension point of the image analysis tools: it turns an id that a host owns (a brand reference image, a generated asset) into
/// the bytes of an image, so the agent can compare or judge it with <c>analyze_image</c> and <c>analyze_images</c>.
/// The framework itself only reads images the user attached to the run's conversation; every other id needs a resolver registered
/// in the service collection. An id selects a resolver by prefix: <c>scheme:reference</c> goes to the resolver whose
/// <see cref="Scheme"/> is <c>scheme</c>, and an id without a registered prefix is a conversation attachment.
/// <para>
/// A resolver is the authorization boundary of its ids. It MUST return only images that belong to <see cref="ImageSourceRequest.TenantId"/>,
/// and, when <see cref="ImageSourceRequest.BrandId"/> is set, only images the run may see for that brand; it MUST apply the host's own
/// sensitivity guards, and it answers <see cref="ImageSourceStatus.Forbidden"/> or <see cref="ImageSourceStatus.NotFound"/> for anything
/// else. The framework never reads another tenant's bytes on its own, and it still enforces the size limit and the media type
/// allow-list on whatever the resolver returns, but it cannot know what a host id means.
/// </para>
/// </summary>
public interface IImageSourceResolver
{
    /// <summary>The prefix this resolver handles: lower case letters, digits, <c>-</c> or <c>_</c>, 2 to 32 characters, starting with a letter.</summary>
    string Scheme { get; }

    /// <summary>Returns the image for the request.</summary>
    ValueTask<ImageSourceResult> ResolveAsync(ImageSourceRequest request, CancellationToken cancellationToken = default);
}
