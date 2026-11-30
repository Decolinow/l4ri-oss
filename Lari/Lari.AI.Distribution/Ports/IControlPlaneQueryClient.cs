using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Ports;

/// <summary>Module-plane side: pull tenant-scoped config/data from the control plane.</summary>
public interface IControlPlaneQueryClient
{
    /// <summary>Sends a query to the control plane and returns its answer.</summary>
    /// <param name="request">The query, including the calling target's name and the signed tenant claim.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The response; failures the control plane reports are carried in it rather than thrown.</returns>
    Task<ControlPlaneQueryResponse> QueryAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default);
}
