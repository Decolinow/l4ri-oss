using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Memory.Tests.Infrastructure;

/// <summary>
/// In-process <see cref="IModuleInvocationClient"/> that dispatches
/// directly to a handler, bypassing any real transport — lets
/// <c>RemoteMemoryResultRanker</c> tests exercise the exact same
/// request/response mapping a real gRPC round trip would use, without
/// needing a network.
/// </summary>
internal sealed class LoopbackModuleInvocationClient(IModuleInvocationHandler handler) : IModuleInvocationClient
{
    public IReadOnlyList<ModuleInvocationRequest> Requests => _requests;
    private readonly List<ModuleInvocationRequest> _requests = [];

    public Task<ModuleInvocationResponse> InvokeAsync(
        DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        _requests.Add(request);
        return handler.HandleAsync(request, cancellationToken);
    }

    public IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
        DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        _requests.Add(request);
        return handler.HandleStreamAsync(request, cancellationToken);
    }
}
