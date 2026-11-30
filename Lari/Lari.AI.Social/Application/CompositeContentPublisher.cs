using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;

namespace Lari.AI.Social.Application;

/// <summary>
/// Routes each publish to the adapter whose <see cref="IContentPublishingAdapter.SupportedNetworks"/> contains the content network
/// (trimmed and lower-cased). The adapter list is snapshotted at construction, so the instance is immutable and safe for concurrent use.
/// </summary>
/// <param name="adapters">The enabled adapters, evaluated in enumeration order; the first match wins.</param>
public sealed class CompositeContentPublisher(
    IEnumerable<IContentPublishingAdapter> adapters) : IContentPublisher
{
    private readonly IReadOnlyList<IContentPublishingAdapter> _adapters = adapters.ToArray();

    /// <summary>Publishes through the adapter registered for the content's network.</summary>
    /// <remarks>
    /// Returns failed results instead of throwing: <c>network_not_configured</c> when no adapter supports the network,
    /// <c>network_account_routing_not_supported</c> when a social account is selected in the metadata but the adapter does not support account routing,
    /// and <c>network_account_selection_invalid</c> when an account key is present with a blank value (the caller asked for account routing, so the blank
    /// value must not fall back to the host-level credential, see <see cref="PlatformMetadataReader.HasAccountKey"/>).
    /// A selected account never falls back to a host-level credential. All failures are not retryable.
    /// </remarks>
    /// <param name="content">The content to publish; <c>Network</c> selects the adapter.</param>
    /// <param name="cancellationToken">Token forwarded to the adapter.</param>
    /// <returns>The adapter result, or one of the failures above.</returns>
    public Task<PublishResult> PublishAsync(
        PublishableContent content,
        CancellationToken cancellationToken)
    {
        var network = content.Network.Trim().ToLowerInvariant();
        var adapter = _adapters.FirstOrDefault(candidate =>
            candidate.SupportedNetworks.Contains(network));
        if (adapter is null)
        {
            return Task.FromResult(PublishResult.Failure(
                "network_not_configured",
                $"No content-publishing adapter is configured for network '{network}'."));
        }

        if (HasAccountRoutingRequest(content) && !PublishingAccountMetadata.TryGetSelectedAccount(content, out _))
        {
            return Task.FromResult(PublishResult.Failure(
                "network_account_selection_invalid",
                $"The '{network}' content names a social account key with a blank value; refusing host-level fallback."));
        }

        if (HasAccountRoutingRequest(content) && !adapter.SupportsAccountRouting)
        {
            return Task.FromResult(PublishResult.Failure(
                "network_account_routing_not_supported",
                $"The '{network}' adapter cannot publish to a selected tenant account yet; refusing host-level fallback."));
        }

        return adapter.PublishAsync(content, cancellationToken);
    }

    private static bool HasAccountRoutingRequest(PublishableContent content)
        => PlatformMetadataReader.HasAccountKey(content.PlatformMetadata);
}
