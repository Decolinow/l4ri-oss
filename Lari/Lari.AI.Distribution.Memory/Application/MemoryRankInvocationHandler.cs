using System.Text.Json;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Contracts;

namespace Lari.AI.Distribution.Memory.Application;

/// <summary>
/// Module-plane side <see cref="IModuleInvocationHandler"/> for the
/// <c>"memory"</c> capability: deserializes the payload and calls the
/// worker's own, already-wired <see cref="IMemoryResultRanker"/> (typically
/// a <c>FusedMemoryRanker</c> constructed from the worker's local fusion
/// strategy) — reused completely unmodified. Claim verification already happened one layer below, in
/// <c>GrpcModuleInvocationServer</c>, so this handler only ever sees an
/// already-authenticated tenant/capability/operation.
/// </summary>
public sealed class MemoryRankInvocationHandler(IMemoryResultRanker ranker) : IModuleInvocationHandler
{
    private const int SchemaVersion = 1;

    /// <inheritdoc/>
    /// <remarks>Always <c>memory</c>.</remarks>
    public string Capability => "memory";

    /// <inheritdoc/>
    /// <remarks>Handles the <c>rank</c> operation. Any failure other than cancellation, including an unknown operation, is returned as a failure response (<c>memory-handler-error</c> carries the exception message) instead of being thrown.</remarks>
    public async Task<ModuleInvocationResponse> HandleAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return request.Operation switch
            {
                "rank" => await HandleRankAsync(request, cancellationToken),
                _ => ModuleInvocationResponse.Failure(
                    request.CorrelationId,
                    DistributionErrorCode.InvalidRequest,
                    $"Unknown memory operation '{request.Operation}'."),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ModuleInvocationResponse.Failure(request.CorrelationId, "memory-handler-error", ex.Message);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Not supported: always throws <see cref="NotSupportedException"/>.</remarks>
    public IAsyncEnumerable<ModuleInvocationChunk> HandleStreamAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("The memory capability does not support streaming invocation.");

    private async Task<ModuleInvocationResponse> HandleRankAsync(
        ModuleInvocationRequest request, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Deserialize<MemoryRankRequestPayload>(request.Payload.Span)
            ?? throw new InvalidOperationException("Empty 'rank' payload.");

        var ranked = ranker.Rank(payload.ResultsByBackend, payload.Policy);

        var responsePayload = new MemoryRankResponsePayload(SchemaVersion, ranked);
        return ModuleInvocationResponse.Ok(
            request.CorrelationId, JsonSerializer.SerializeToUtf8Bytes(responsePayload));
    }
}
