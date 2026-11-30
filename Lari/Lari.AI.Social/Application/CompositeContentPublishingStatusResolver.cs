using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;

namespace Lari.AI.Social.Application;

/// <summary>
/// Composes optional provider status adapters. Unknown is explicit: the
/// reconciler must not turn an accepted publish into a local failure merely
/// because a provider status endpoint was not configured.
/// </summary>
public sealed class CompositeContentPublishingStatusResolver(
    IEnumerable<IContentPublishingStatusAdapter> adapters) : IContentPublishingStatusResolver
{
    private readonly IReadOnlyList<IContentPublishingStatusAdapter> _adapters = adapters.ToArray();

    /// <summary>Looks up the status through the adapter registered for the request's network.</summary>
    /// <remarks>When no adapter supports the network the result is an <c>Unknown</c> snapshot with code <c>status_not_configured</c>; the adapter receives the request with the network trimmed and lower-cased.</remarks>
    /// <param name="request">The reconciliation request.</param>
    /// <param name="cancellationToken">Token forwarded to the adapter.</param>
    /// <returns>The adapter's snapshot, or an <c>Unknown</c> snapshot.</returns>
    public Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        var network = request.Network.Trim().ToLowerInvariant();
        var adapter = _adapters.FirstOrDefault(candidate => candidate.SupportedNetworks.Contains(network));
        return adapter is null
            ? Task.FromResult(PublishingStatusSnapshot.Unknown(
                "status_not_configured",
                $"No publishing status adapter is configured for network '{network}'."))
            : adapter.GetStatusAsync(request with { Network = network }, cancellationToken);
    }
}
