using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Contracts;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Control-plane side <see cref="IRagService"/>: resolves this tenant's
/// bound <see cref="DistributionTarget"/> for the <c>"retrieval"</c>
/// capability (falling back to the capability's default target), signs a
/// <see cref="TenantClaim"/> with that target's <c>ServiceToken</c>, and
/// dispatches over <see cref="IModuleInvocationClient"/>.
/// Bound to one tenant for its lifetime, mirroring
/// <c>DefaultRagService</c>'s per-tenant construction via
/// <see cref="IRagServiceFactory"/>. Every call carries <c>embeddingModuleName</c> and <c>embeddingModel</c>, and the embedding
/// calls the worker reports are recorded on <c>usageTracker</c> under <c>purposes</c> (RAG ingest and search when null).
/// </summary>
public sealed class RemoteRagService(
    string tenantId,
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient,
    IEmbeddingUsageTracker? usageTracker = null,
    string? embeddingModuleName = null,
    string? embeddingModel = null,
    EmbeddingUsagePurposes? purposes = null) : IRagService
{
    private const string Capability = "retrieval";
    private const int SchemaVersion = 1;
    private readonly EmbeddingUsagePurposes _purposes = purposes ?? EmbeddingUsagePurposes.Rag;

    /// <inheritdoc/>
    /// <remarks>Sends the documents as one <c>ingest</c> call to the tenant's retrieval worker. A write, so it is never marked idempotent and never retried. Throws <see cref="DistributionException"/> when the worker reports a failure, and <see cref="DistributionTargetNotFoundException"/> when no target can be resolved.</remarks>
    public async Task IngestAsync(
        string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
    {
        var payload = new RetrievalIngestRequestPayload(
            SchemaVersion, collectionName, documents.ToList(), embeddingModuleName, embeddingModel);
        // Ingest is a write: it is never marked idempotent, so a transient failure
        // after the worker committed cannot cause the documents to be indexed twice.
        await DispatchAsync("ingest", payload, collectionName, _purposes.Ingest, isIdempotent: false, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Sends a <c>search</c> call to the tenant's retrieval worker; the call is idempotent and may be retried by the client. Throws <see cref="DistributionException"/> when the worker reports a failure or returns an empty response.</remarks>
    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName, string query, int limit, CancellationToken cancellationToken)
        => SearchCoreAsync(collectionName, query, filter: null, limit, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Same as the overload without a filter, with the filter sent in the payload. The filter values arrive at the worker as JSON elements.</remarks>
    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName,
        string query,
        IDictionary<string, object> filter,
        int limit,
        CancellationToken cancellationToken)
        => SearchCoreAsync(collectionName, query, filter, limit, cancellationToken);

    private async Task<IReadOnlyList<RagQueryResult>> SearchCoreAsync(
        string collectionName,
        string query,
        IDictionary<string, object>? filter,
        int limit,
        CancellationToken cancellationToken)
    {
        var requestPayload = new RetrievalSearchRequestPayload(
            SchemaVersion, collectionName, query, limit, filter, embeddingModuleName, embeddingModel);
        var (target, response) = await DispatchAsync(
            "search", requestPayload, collectionName, _purposes.Search, isIdempotent: true, cancellationToken);
        var result = JsonSerializer.Deserialize<RetrievalSearchResponsePayload>(response.Payload.Span)
            ?? throw new DistributionException(
                DistributionErrorCode.InvalidRequest,
                $"The '{target.Name}' worker returned an empty response for 'search'.");
        return result.Results;
    }

    // Both responses, and a failure that follows embedding calls, list those calls under "Usage".
    private async Task RecordUsageAsync(
        ModuleInvocationResponse response,
        EmbeddingUsagePurpose purpose,
        string collectionName,
        CancellationToken cancellationToken)
    {
        if (usageTracker is null || response.Payload.IsEmpty)
        {
            return;
        }

        var calls = JsonSerializer.Deserialize<RetrievalIngestResponsePayload>(response.Payload.Span)?.Usage ?? [];
        foreach (var call in calls)
        {
            await usageTracker.TrackAsync(
                purpose,
                tenantId,
                call.Tokens,
                moduleName: call.ModuleName,
                model: call.Model,
                collectionName: collectionName,
                cancellationToken: cancellationToken,
                isEstimated: call.IsEstimated);
        }
    }

    private async Task<(DistributionTarget Target, ModuleInvocationResponse Response)> DispatchAsync(
        string operation,
        object requestPayload,
        string collectionName,
        EmbeddingUsagePurpose purpose,
        bool isIdempotent,
        CancellationToken cancellationToken)
    {
        var target = await ResolveTargetAsync(cancellationToken);
        var claim = claimSigner.Sign(tenantId, Capability, operation, target.Name, target.ServiceToken);
        var request = new ModuleInvocationRequest(
            tenantId,
            Capability,
            operation,
            Guid.NewGuid().ToString("N"),
            claim,
            JsonSerializer.SerializeToUtf8Bytes(requestPayload, requestPayload.GetType()),
            IsIdempotent: isIdempotent);

        var response = await invocationClient.InvokeAsync(target, request, cancellationToken);
        await RecordUsageAsync(response, purpose, collectionName, cancellationToken);
        if (!response.Success)
        {
            throw new DistributionException(
                response.ErrorCode ?? "retrieval-remote-error",
                response.ErrorMessage ?? $"Remote '{operation}' call to target '{target.Name}' failed.");
        }

        return (target, response);
    }

    private async Task<DistributionTarget> ResolveTargetAsync(CancellationToken cancellationToken)
    {
        var binding = await tenantBindingStore.GetAsync(tenantId, Capability, cancellationToken);
        if (binding is not null && targetCatalog.TryGet(Capability, binding.TargetName, out var explicitTarget))
        {
            return explicitTarget;
        }

        return targetCatalog.GetDefault(Capability)
            ?? throw new DistributionTargetNotFoundException(Capability, binding?.TargetName ?? "(none configured)");
    }
}
