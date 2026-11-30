using Microsoft.Extensions.Diagnostics.HealthChecks;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Readiness check of the MongoDB persistence: a <c>ping</c> against the configured database with its own short timeout
/// (the driver would wait 30 seconds for server selection, longer than a readiness probe allows). The result names no
/// server, user or connection string.
/// </summary>
internal sealed class MongoReadinessHealthCheck(IMongoDatabase database) : IHealthCheck
{
    internal static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PingTimeout);
        try
        {
            await database.RunCommandAsync<BsonDocument>(
                new BsonDocument("ping", 1),
                cancellationToken: timeout.Token);
            return HealthCheckResult.Healthy("MongoDB is reachable");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The driver message names the server; the result carries none of it.
            return HealthCheckResult.Unhealthy("MongoDB is not reachable");
        }
    }
}
