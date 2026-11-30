using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Records embedding usage from every embedding call site (RAG ingest/search,
/// memory write/search, semantic chunking). A no-op when no
/// <see cref="IEmbeddingUsageStore"/> is wired. <c>isEstimated</c> marks a token count the
/// caller estimated because the provider reported none; it is stored on the ledger row.
/// </summary>
public interface IEmbeddingUsageTracker
{
    /// <summary>
    /// Records an embedding or supporting model call of the given purpose. <paramref name="isEstimated"/> marks token counts that are estimates.
    /// </summary>
    ValueTask TrackAsync(
        EmbeddingUsagePurpose purpose,
        string tenantId,
        int tokens,
        string? moduleName = null,
        string? model = null,
        string? userId = null,
        string? sessionId = null,
        string? runId = null,
        string? agentId = null,
        string? collectionName = null,
        CancellationToken cancellationToken = default,
        bool isEstimated = false);
}
