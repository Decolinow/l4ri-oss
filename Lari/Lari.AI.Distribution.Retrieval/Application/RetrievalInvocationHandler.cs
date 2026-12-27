using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Contracts;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Module-plane side <see cref="IModuleInvocationHandler"/> for the <c>"retrieval"</c> capability: checks that the collection
/// belongs to the request's tenant, then runs the call on a service of <paramref name="ragServiceFactory"/> built for that tenant
/// with the collection's embedding module and model. Claim verification already happened one layer below, in
/// <c>GrpcModuleInvocationServer</c>; the claim covers the tenant and the operation, not the payload.
/// </summary>
/// <param name="ragServiceFactory">The worker's factory; give it <paramref name="usage"/> as its usage tracker.</param>
/// <param name="vectorStore">The worker's vector store.</param>
/// <param name="collections">Answers which collections the tenant owns.</param>
/// <param name="usage">Collects the embedding calls that are returned to the control plane.</param>
public sealed class RetrievalInvocationHandler(
    IRagServiceFactory ragServiceFactory,
    IVectorStore vectorStore,
    IRetrievalCollectionResolver collections,
    RetrievalUsageCollector usage) : IModuleInvocationHandler
{
    private const int SchemaVersion = 1;

    /// <summary>The error code of a call that names a collection the tenant does not own, or that does not exist.</summary>
    public const string CollectionNotFoundCode = "retrieval-collection-not-found";

    /// <inheritdoc/>
    /// <remarks>Always <c>retrieval</c>.</remarks>
    public string Capability => "retrieval";

    /// <inheritdoc/>
    /// <remarks>Handles the <c>search</c> and <c>ingest</c> operations. A collection that is not the tenant's is answered with <see cref="CollectionNotFoundCode"/>. Any failure other than cancellation, including an unknown operation, is returned as a failure response (<c>retrieval-handler-error</c> carries the exception message) instead of being thrown.</remarks>
    public async Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        var calls = usage.Collect();
        try
        {
            return request.Operation switch
            {
                "search" => await HandleSearchAsync(request, calls, cancellationToken),
                "ingest" => await HandleIngestAsync(request, calls, cancellationToken),
                _ => ModuleInvocationResponse.Failure(
                    request.CorrelationId,
                    DistributionErrorCode.InvalidRequest,
                    $"Unknown retrieval operation '{request.Operation}'."),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Embedding calls made before the failure are billed all the same, so the failure carries them.
            return ModuleInvocationResponse.Failure(request.CorrelationId, "retrieval-handler-error", ex.Message) with
            {
                Payload = JsonSerializer.SerializeToUtf8Bytes(new RetrievalIngestResponsePayload(SchemaVersion, calls)),
            };
        }
    }

    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The retrieval capability does not support streaming invocation.");

    private async Task<ModuleInvocationResponse> HandleSearchAsync(
        ModuleInvocationRequest request, List<RetrievalUsage> calls, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<RetrievalSearchRequestPayload>(request.Payload.Span)
            ?? throw new InvalidOperationException("Empty 'search' payload.");

        var rag = await CreateServiceAsync(
            request.TenantId, payload.CollectionName, payload.EmbeddingModuleName, payload.EmbeddingModel, cancellationToken);
        if (rag is null)
        {
            return CollectionNotFound(request, payload.CollectionName);
        }

        var results = payload.Filter is null
            ? await rag.SearchAsync(payload.CollectionName, payload.Query, payload.Limit, cancellationToken)
            : await rag.SearchAsync(
                payload.CollectionName, payload.Query, Typed(payload.Filter), payload.Limit, cancellationToken);

        var responsePayload = new RetrievalSearchResponsePayload(SchemaVersion, results, calls);
        return ModuleInvocationResponse.Ok(
            request.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(responsePayload));
    }

    private async Task<ModuleInvocationResponse> HandleIngestAsync(
        ModuleInvocationRequest request, List<RetrievalUsage> calls, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<RetrievalIngestRequestPayload>(request.Payload.Span)
            ?? throw new InvalidOperationException("Empty 'ingest' payload.");

        var rag = await CreateServiceAsync(
            request.TenantId, payload.CollectionName, payload.EmbeddingModuleName, payload.EmbeddingModel, cancellationToken);
        if (rag is null)
        {
            return CollectionNotFound(request, payload.CollectionName);
        }

        var documents = payload.Documents
            .Select(document => document.Metadata is null ? document : document with { Metadata = Typed(document.Metadata) })
            .ToList();
        await rag.IngestAsync(payload.CollectionName, documents, cancellationToken);

        var responsePayload = new RetrievalIngestResponsePayload(SchemaVersion, calls);
        return ModuleInvocationResponse.Ok(
            request.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(responsePayload));
    }

    // Null when the tenant owns no such collection. A module or model the request does not name comes from the collection.
    private async Task<IRagService?> CreateServiceAsync(
        string tenantId, string collectionName, string? moduleName, string? model, CancellationToken cancellationToken)
    {
        var collection = await collections.ResolveAsync(tenantId, collectionName, cancellationToken);
        return collection is null
            ? null
            : await ragServiceFactory.CreateAsync(
                vectorStore,
                tenantId,
                moduleName ?? collection.EmbeddingModuleName,
                EmbeddingUsagePurposes.Rag,
                model ?? collection.EmbeddingModel,
                cancellationToken);
    }

    private static ModuleInvocationResponse CollectionNotFound(ModuleInvocationRequest request, string collectionName)
        => ModuleInvocationResponse.Failure(
            request.CorrelationId, CollectionNotFoundCode, $"The tenant has no collection '{collectionName}'.");

    // Values of an object dictionary arrive as JSON elements, which a store would keep and match as text.
    private static Dictionary<string, object> Typed(IDictionary<string, object> values)
        => values.ToDictionary(entry => entry.Key, entry => entry.Value is JsonElement element ? Typed(element) : entry.Value);

    private static object Typed(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!,
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? (object)integer : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => element,
    };
}
