using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Ports;

/// <summary>A network-specific provider status lookup, composed behind <see cref="IContentPublishingStatusResolver"/>.</summary>
public interface IContentPublishingStatusAdapter
{
    /// <summary>Lower-case network ids this adapter can look up.</summary>
    IReadOnlySet<string> SupportedNetworks { get; }

    /// <summary>Reads the remote status of an accepted publish.</summary>
    /// <param name="request">The post to reconcile.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The latest observed status; <c>Unknown</c> when it cannot be determined.</returns>
    Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Provider-neutral status lookup used by content reconciliation jobs.</summary>
public interface IContentPublishingStatusResolver
{
    /// <summary>Reads the remote status of an accepted publish.</summary>
    /// <param name="request">The post to reconcile.</param>
    /// <param name="cancellationToken">Token to cancel the lookup.</param>
    /// <returns>The latest observed status; <c>Unknown</c> when it cannot be determined.</returns>
    Task<PublishingStatusSnapshot> GetStatusAsync(
        PublishingStatusRequest request,
        CancellationToken cancellationToken = default);
}
