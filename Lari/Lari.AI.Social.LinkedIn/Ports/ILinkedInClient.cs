using Lari.AI.Social.Domain;

namespace Lari.AI.Social.LinkedIn.Ports;

/// <summary>Boundary to the LinkedIn UGC Posts API for publishing a post.</summary>
public interface ILinkedInClient
{
    /// <summary>Publishes one post.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the post URN, or a classified failure.</returns>
    Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>Publishes one post with one image. A client that cannot upload images answers <c>media_not_supported</c>.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="image">The image to upload and attach.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the post URN, or a classified failure.</returns>
    Task<PublishResult> PublishImageAsync(PublishableContent content, LinkedInImage image, string idempotencyKey, CancellationToken cancellationToken)
        => Task.FromResult(PublishResult.Failure("media_not_supported", "This LinkedIn client cannot upload images."));
}

/// <summary>An image read from storage, ready to be uploaded to LinkedIn.</summary>
/// <param name="Bytes">The file content.</param>
/// <param name="ContentType">The type detected from the content: <c>image/jpeg</c>, <c>image/png</c> or <c>image/gif</c>.</param>
public sealed record LinkedInImage(ReadOnlyMemory<byte> Bytes, string ContentType)
{
    /// <summary>Largest image file the adapter uploads.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;
}
