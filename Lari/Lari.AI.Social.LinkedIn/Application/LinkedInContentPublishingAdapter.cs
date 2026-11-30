using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Application;

namespace Lari.AI.Social.LinkedIn.Application;

/// <summary>
/// Publishes text posts to LinkedIn. It checks the network and the idempotency key, then delegates to <see cref="ILinkedInClient"/>; all HTTP behaviour lives in the client.
/// </summary>
/// <param name="client">The LinkedIn API client that performs the publish.</param>
/// <param name="credentialResolver">Optional resolver for a selected social account's token; without it account routing is not supported.</param>
public sealed class LinkedInContentPublishingAdapter(
    ILinkedInClient client,
    ISocialAccountCredentialResolver? credentialResolver = null) : IContentPublishingAdapter
{
    /// <summary>The single network <c>linkedin</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedNetworks { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "linkedin" };

    /// <summary><c>true</c> when an <see cref="ISocialAccountCredentialResolver"/> was supplied.</summary>
    public bool SupportsAccountRouting => credentialResolver is not null;

    /// <summary>Publishes one post.</summary>
    /// <remarks>Returns non-retryable failures <c>unsupported_channel</c> for another network and <c>missing_idempotency_key</c> when the content has no usable key; anything else is the client's result.</remarks>
    /// <param name="content">The content to publish.</param>
    /// <param name="cancellationToken">Token to cancel the publish.</param>
    /// <returns>The client's result, or one of the failures above.</returns>
    public Task<PublishResult> PublishAsync(PublishableContent content, CancellationToken cancellationToken)
        => !SupportedNetworks.Contains(content.Network)
            ? Task.FromResult(PublishResult.Failure("unsupported_channel", "The LinkedIn adapter only handles the linkedin channel."))
            : IdempotencyKeyRequirement.Check(content) is { } missingKey
                ? Task.FromResult(missingKey)
                : client.PublishAsync(content, content.IdempotencyKey!, cancellationToken);
}
