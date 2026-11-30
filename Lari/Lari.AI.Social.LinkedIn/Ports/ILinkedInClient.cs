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
}
