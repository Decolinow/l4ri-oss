using System.Text.Json;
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
/// <see cref="IRagServiceFactory"/>.
/// </summary>
public sealed class RemoteRagService(
    string tenantId,
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient) : IRagService
{
    private const string Capability = "retrieval";
    private const int SchemaVersion = 1;

    /// <inheritdoc/>
    /// <remarks>Sends the documents as one <c>ingest</c> call to the tenant's retrieval worker. A write, so it is never marked idempotent and never retried. Throws <see cref="DistributionException"/> when the worker reports a failure, and <see cref="DistributionTargetNotFoundException"/> when no target can be resolved.</remarks>
    public async Task IngestAsync(
        string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
    {
        var payload = new RetrievalIngestRequestPayload(SchemaVersion, collectionName, documents.ToList());
        // Ingest is a write: it is never marked idempotent, so a transient failure
        // after the worker committed cannot cause the documents to be indexed twice.
        await InvokeAsync("ingest", payload, isIdempotent: false, cancellationToken);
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
        var requestPayload = new RetrievalSearchRequestPayload(SchemaVersion, collectionName, query, limit, filter);
        var response = await InvokeAsync<RetrievalSearchResponsePayload>(
            "search", requestPayload, isIdempotent: true, cancellationToken);
        return response.Results;
    }

    private async Task<TResponse> InvokeAsync<TResponse>(
        string operation, object requestPayload, bool isIdempotent, CancellationToken cancellationToken)
    {
        var (target, response) = await DispatchAsync(operation, requestPayload, isIdempotent, cancellationToken);
        return JsonSerializer.Deserialize<TResponse>(response.Payload.Span)
            ?? throw new DistributionException(
                DistributionErrorCode.InvalidRequest,
                $"The '{target.Name}' worker returned an empty response for '{operation}'.");
    }

    private async Task InvokeAsync(
        string operation, object requestPayload, bool isIdempotent, CancellationToken cancellationToken)
        => await DispatchAsync(operation, requestPayload, isIdempotent, cancellationToken);

    private async Task<(DistributionTarget Target, ModuleInvocationResponse Response)> DispatchAsync(
        string operation, object requestPayload, bool isIdempotent, CancellationToken cancellationToken)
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
