using Lari.AI.Distribution.Contracts;

namespace Lari.AI.Distribution.Ports;

/// <summary>Module-plane side: answers a dispatched call for one capability.</summary>
public interface IModuleInvocationHandler
{
    /// <summary>The capability this handler answers; the registry key (case-insensitive).</summary>
    string Capability { get; }

    /// <summary>Answers a dispatched call for the handler's capability.</summary>
    /// <param name="request">The call.</param>
    /// <param name="cancellationToken">Cancels the handling.</param>
    /// <returns>The response with the result or an error.</returns>
    Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Answers a dispatched call by streaming the result in chunks.</summary>
    /// <param name="request">The call.</param>
    /// <param name="cancellationToken">Cancels the handling.</param>
    /// <returns>The chunks, in order.</returns>
    IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default);
}
