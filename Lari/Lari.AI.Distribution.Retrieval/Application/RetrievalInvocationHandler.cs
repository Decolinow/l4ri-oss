using System.Text.Json;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Contracts;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Module-plane side <see cref="IModuleInvocationHandler"/> for the
/// <c>"retrieval"</c> capability: deserializes the payload and calls the
/// worker's own, already-wired <see cref="IRagService"/> (typically a
/// <c>DefaultRagService</c> constructed from the worker's local
/// <c>IVectorStore</c>/embedding generator) — reused completely
/// unmodified ("the handler reuses
/// today's Runtime retrieval code, it just receives its config over the
/// wire"). Claim verification already happened one layer below, in
/// <c>GrpcModuleInvocationServer</c>, so this handler only ever sees an
/// already-authenticated tenant/capability/operation.
/// </summary>
public sealed class RetrievalInvocationHandler(IRagService ragService) : IModuleInvocationHandler
{
    private const int SchemaVersion = 1;

    /// <inheritdoc/>
    /// <remarks>Always <c>retrieval</c>.</remarks>
    public string Capability => "retrieval";

    /// <inheritdoc/>
    /// <remarks>Handles the <c>search</c> and <c>ingest</c> operations. Any failure other than cancellation, including an unknown operation, is returned as a failure response (<c>retrieval-handler-error</c> carries the exception message) instead of being thrown.</remarks>
    public async Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return request.Operation switch
            {
                "search" => await HandleSearchAsync(request, cancellationToken),
                "ingest" => await HandleIngestAsync(request, cancellationToken),
                _ => ModuleInvocationResponse.Failure(
                    request.CorrelationId,
                    DistributionErrorCode.InvalidRequest,
                    $"Unknown retrieval operation '{request.Operation}'."),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ModuleInvocationResponse.Failure(request.CorrelationId, "retrieval-handler-error", ex.Message);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The retrieval capability does not support streaming invocation.");

    private async Task<ModuleInvocationResponse> HandleSearchAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<RetrievalSearchRequestPayload>(request.Payload.Span)
            ?? throw new InvalidOperationException("Empty 'search' payload.");

        var results = payload.Filter is null
            ? await ragService.SearchAsync(payload.CollectionName, payload.Query, payload.Limit, cancellationToken)
            : await ragService.SearchAsync(
                payload.CollectionName, payload.Query, payload.Filter, payload.Limit, cancellationToken);

        var responsePayload = new RetrievalSearchResponsePayload(SchemaVersion, results);
        return ModuleInvocationResponse.Ok(
            request.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(responsePayload));
    }

    private async Task<ModuleInvocationResponse> HandleIngestAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<RetrievalIngestRequestPayload>(request.Payload.Span)
            ?? throw new InvalidOperationException("Empty 'ingest' payload.");

        await ragService.IngestAsync(payload.CollectionName, payload.Documents, cancellationToken);

        var responsePayload = new RetrievalIngestResponsePayload(SchemaVersion);
        return ModuleInvocationResponse.Ok(
            request.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(responsePayload));
    }
}
