using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// <see cref="IRetrievalCollectionResolver"/> that asks the control plane for the tenant's collections
/// (<see cref="RetrievalControlPlaneQueryHandler.ListEnabledCollections"/>) on every call, so a deleted collection is refused at
/// once. A query the control plane refuses or cannot answer throws, so the request fails.
/// </summary>
public sealed class ControlPlaneRetrievalCollectionResolver(
    IControlPlaneQueryClient queryClient,
    ITenantClaimSigner claimSigner,
    string targetName,
    string serviceToken) : IRetrievalCollectionResolver
{
    private const string Capability = "retrieval";

    /// <inheritdoc/>
    /// <exception cref="DistributionException">The control plane answered with a failure.</exception>
    public async ValueTask<RagCollectionRecord?> ResolveAsync(
        string tenantId, string vectorStoreName, CancellationToken cancellationToken = default)
    {
        const string query = RetrievalControlPlaneQueryHandler.ListEnabledCollections;
        var claim = claimSigner.Sign(tenantId, Capability, query, targetName, serviceToken);
        var response = await queryClient.QueryAsync(
            new ControlPlaneQueryRequest(tenantId, Capability, targetName, query, claim, new Dictionary<string, string>()),
            cancellationToken);
        if (!response.Success)
        {
            throw new DistributionException(
                response.ErrorCode ?? DistributionErrorCode.InvalidRequest,
                response.ErrorMessage ?? "The control plane did not list the tenant's collections.");
        }

        var collections = JsonSerializer.Deserialize<List<RagCollectionRecord>>(response.Payload.Span) ?? [];
        return collections.FirstOrDefault(collection =>
            string.Equals(collection.VectorStoreName, vectorStoreName, StringComparison.Ordinal));
    }
}
