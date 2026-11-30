using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Ports;

/// <summary>Control-plane side: answers a query for one capability.</summary>
public interface IControlPlaneQueryHandler
{
    /// <summary>The capability this handler answers; the registry key (case-insensitive).</summary>
    string Capability { get; }

    /// <summary>Answers a query for the handler's capability.</summary>
    /// <param name="request">The query.</param>
    /// <param name="cancellationToken">Cancels the handling.</param>
    /// <returns>The response with the result or an error.</returns>
    Task<ControlPlaneQueryResponse> HandleAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default);
}
