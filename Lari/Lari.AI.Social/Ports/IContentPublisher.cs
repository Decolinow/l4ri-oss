using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Ports;

/// <summary>Publishes one <see cref="PublishableContent"/> item over a content-publishing transport.</summary>
public interface IContentPublisher
{
    /// <summary>Attempts to publish one item.</summary>
    /// <param name="content">The content to publish.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result describing success (with the post id) or a classified failure.</returns>
    Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken);
}
