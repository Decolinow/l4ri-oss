using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Threads.Ports;

/// <summary>Boundary to the two-step publishing flow of the Threads API.</summary>
public interface IThreadsClient
{
    /// <summary>Publishes one post: text, or text with one image that Threads fetches from <paramref name="imageUrl"/>.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="imageUrl">Public address of the image, or <c>null</c> for a text post.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the post id, or a classified failure.</returns>
    Task<PublishResult> PublishAsync(PublishableContent content, string? imageUrl, string idempotencyKey, CancellationToken cancellationToken);
}
