using System.Text;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Grpc.Tests.Infrastructure;

/// <summary>Echoes the query name back as the response payload, to prove a real round trip.</summary>
internal sealed class FakeControlPlaneQueryHandler(string capability) : IControlPlaneQueryHandler
{
    public string Capability { get; } = capability;

    public Task<ControlPlaneQueryResponse> HandleAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult(ControlPlaneQueryResponse.Ok(Encoding.UTF8.GetBytes(request.QueryName)));
}
