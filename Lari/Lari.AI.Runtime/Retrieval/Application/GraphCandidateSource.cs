using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Fetches graph candidates for <see cref="FusionStrategyKind.GraphVector"/> under the configured latency budget. The tenant is
/// always passed to the backend, results are narrowed to one collection and optionally to one document, and any timeout or backend failure yields an
/// empty list so the search continues with vector results; only cancellation by the caller propagates.
/// </summary>
internal static class GraphCandidateSource
{
    public static async Task<IReadOnlyList<RankedResult>> SearchAsync(
        IGraphRetrievalBackend backend,
        string tenantId,
        string query,
        int limit,
        TimeSpan budget,
        string? documentIdFilter,
        Guid? collectionId,
        ILogger logger,
        CancellationToken cancellationToken,
        Action<string>? onDegraded = null)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return [];
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        try
        {
            var results = await backend.SearchAsync(tenantId, query, limit, collectionId, timeout.Token);
            if (documentIdFilter is null)
            {
                return results;
            }

            return results
                .Where(result => result.Metadata?.TryGetValue(RagMetadataKeys.DocumentId, out var documentId) == true
                    && documentId?.ToString() == documentIdFilter)
                .ToArray();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Graph retrieval exceeded its {Budget} budget for tenant {TenantId}; continuing with vector results only.",
                budget,
                tenantId);
            onDegraded?.Invoke("timeout");
            return [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(
                exception,
                "Graph retrieval failed for tenant {TenantId}; continuing with vector results only.",
                tenantId);
            onDegraded?.Invoke("failed");
            return [];
        }
    }
}
