using Qdrant.Client;

namespace Lari.AI.Hosting.Status;

/// <summary>Probe of the host-default Qdrant: the health call of the gRPC client. A healthy answer shows the server version.</summary>
internal sealed class QdrantStatusHealthCheck(Func<CancellationToken, Task<string?>> version, TimeSpan? timeout = null)
    : StatusProbeCheck("Qdrant", timeout ?? DefaultTimeout)
{
    protected override async Task<string?> ProbeAsync(CancellationToken cancellationToken)
    {
        var reported = await version(cancellationToken);
        if (string.IsNullOrWhiteSpace(reported))
        {
            return null;
        }

        return reported.StartsWith('v') ? reported : "v" + reported;
    }

    internal static QdrantStatusHealthCheck FromClient(Func<QdrantClient> client)
        => new(async cancellationToken => (await client().HealthAsync(cancellationToken)).Version);
}
