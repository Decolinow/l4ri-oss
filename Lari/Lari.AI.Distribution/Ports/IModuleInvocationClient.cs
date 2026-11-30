using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;

namespace Lari.AI.Distribution.Ports;

/// <summary>
/// Control-plane side: dispatch a call to a module-plane worker. The
/// resolved <see cref="DistributionTarget"/> (endpoint/auth) is supplied by
/// the caller — the client itself holds no fixed destination, since one
/// process may dispatch to many targets across capabilities/tenants.
/// </summary>
public interface IModuleInvocationClient
{
    /// <summary>Dispatches one call to a module-plane worker and waits for the single response.</summary>
    /// <param name="target">The resolved target (endpoint and authentication) to call.</param>
    /// <param name="request">The call, including the signed tenant claim.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The worker's response.</returns>
    Task<ModuleInvocationResponse> InvokeAsync(
        DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Dispatches one call to a module-plane worker and streams the result back in chunks.</summary>
    /// <param name="target">The resolved target (endpoint and authentication) to call.</param>
    /// <param name="request">The call, including the signed tenant claim.</param>
    /// <param name="cancellationToken">Cancels the stream.</param>
    /// <returns>The chunks, in order, ending with one whose <c>IsFinal</c> is <see langword="true"/>.</returns>
    IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
        DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default);
}
