using System.Text;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Grpc.Tests.Infrastructure;

/// <summary>Echoes the UTF-8 text payload back, uppercased, to prove a real round trip.</summary>
internal sealed class FakeModuleInvocationHandler(string capability) : IModuleInvocationHandler
{
    public string Capability { get; } = capability;

    public Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        var text = Encoding.UTF8.GetString(request.Payload.Span);
        var echoed = Encoding.UTF8.GetBytes(text.ToUpperInvariant());
        return Task.FromResult(ModuleInvocationResponse.Ok(request.CorrelationId, echoed));
    }

    public async IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = Encoding.UTF8.GetString(request.Payload.Span);
        var parts = text.Split(' ');
        for (var i = 0; i < parts.Length; i++)
        {
            await Task.Yield();
            yield return new ModuleInvocationChunk(
                request.CorrelationId, i, IsFinal: i == parts.Length - 1, Encoding.UTF8.GetBytes(parts[i]));
        }
    }
}
