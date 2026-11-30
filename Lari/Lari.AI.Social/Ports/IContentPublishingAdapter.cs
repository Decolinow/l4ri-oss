using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Ports;

/// <summary>
/// A network-specific content-publishing adapter (for example Instagram/Facebook, LinkedIn, X). The host composes all
/// enabled adapters behind the provider-agnostic <see cref="IContentPublisher"/> port.
/// </summary>
public interface IContentPublishingAdapter : IContentPublisher
{
    /// <summary>Lower-case network ids (for example <c>facebook</c>) this adapter can publish to.</summary>
    IReadOnlySet<string> SupportedNetworks { get; }

    /// <summary>
    /// True only when the adapter uses <c>socialAccountId</c> metadata to
    /// select the authorized tenant account. The safe default is false so a
    /// selected social account can never silently fall back to a host-level
    /// credential.
    /// </summary>
    bool SupportsAccountRouting => false;
}
