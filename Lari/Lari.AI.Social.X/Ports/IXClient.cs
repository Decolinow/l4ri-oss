using Lari.AI.Social.Domain;

namespace Lari.AI.Social.X.Ports;

/// <summary>Boundary to the X API v2 for publishing a post.</summary>
public interface IXClient
{
    /// <summary>Publishes one post.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="idempotencyKey">Key that is unique per intended post.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>A success result with the X post id, or a classified failure.</returns>
    Task<PublishResult> PublishAsync(PublishableContent content, string idempotencyKey, CancellationToken cancellationToken);
}
