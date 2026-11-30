using System.Text.Json;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Control-plane side <see cref="IControlPlaneQueryHandler"/> for the
/// <c>"retrieval"</c> capability: thin, read-only wrappers over
/// <b>existing</b> Core ports the control plane already owns
/// (<see cref="IRagPolicyStore"/>, <see cref="IRagCatalogStore"/>) — no new
/// store-access code The
/// tenant/target reverse cross-check already happened one layer below, in
/// <c>GrpcControlPlaneQueryServer</c>.
/// </summary>
public sealed class RetrievalControlPlaneQueryHandler(
    IRagPolicyStore policyStore, IRagCatalogStore catalogStore) : IControlPlaneQueryHandler
{
    /// <summary>Query name that returns a RAG policy. Needs the <c>policyId</c> parameter (a GUID).</summary>
    public const string ResolveRagPolicy = "resolve-rag-policy";
    /// <summary>Query name that returns the tenant's RAG collections.</summary>
    public const string ListEnabledCollections = "list-enabled-collections";

    /// <inheritdoc/>
    /// <remarks>Always <c>retrieval</c>.</remarks>
    public string Capability => "retrieval";

    /// <inheritdoc/>
    /// <remarks>Answers <see cref="ResolveRagPolicy"/> and <see cref="ListEnabledCollections"/> as JSON. An unknown query name, a missing or malformed <c>policyId</c> (<c>InvalidRequest</c>) and an unknown policy (<c>policy-not-found</c>) come back as failure responses, not exceptions.</remarks>
    public async Task<ControlPlaneQueryResponse> HandleAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken = default)
        => request.QueryName switch
        {
            ResolveRagPolicy => await ResolveRagPolicyAsync(request, cancellationToken),
            ListEnabledCollections => await ListEnabledCollectionsAsync(request, cancellationToken),
            _ => ControlPlaneQueryResponse.Failure(
                DistributionErrorCode.InvalidRequest, $"Unknown retrieval query '{request.QueryName}'."),
        };

    private async Task<ControlPlaneQueryResponse> ResolveRagPolicyAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken)
    {
        if (!request.Parameters.TryGetValue("policyId", out var policyIdRaw) || !Guid.TryParse(policyIdRaw, out var policyId))
        {
            return ControlPlaneQueryResponse.Failure(
                DistributionErrorCode.InvalidRequest, "A valid 'policyId' parameter is required.");
        }

        var policy = await policyStore.GetAsync(policyId, request.TenantId, cancellationToken);
        return policy is null
            ? ControlPlaneQueryResponse.Failure(
                "policy-not-found", $"No RAG policy '{policyId}' for tenant '{request.TenantId}'.")
            : ControlPlaneQueryResponse.Ok(JsonSerializer.SerializeToUtf8Bytes(policy));
    }

    private async Task<ControlPlaneQueryResponse> ListEnabledCollectionsAsync(
        ControlPlaneQueryRequest request, CancellationToken cancellationToken)
    {
        var collections = await catalogStore.ListCollectionsAsync(request.TenantId, cancellationToken);
        return ControlPlaneQueryResponse.Ok(JsonSerializer.SerializeToUtf8Bytes(collections));
    }
}
