using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Distribution.Retrieval.Contracts;

namespace Lari.AI.Distribution.Retrieval.Application;

/// <summary>
/// Worker-side <see cref="IEmbeddingUsageTracker"/>: a worker has no usage ledger, so this collects the embedding calls of the
/// request being handled and <see cref="RetrievalInvocationHandler"/> returns them to the control plane. Give the same instance
/// to the worker's <c>IRagServiceFactory</c> and to the handler. Calls made outside a request are not kept.
/// </summary>
public sealed class RetrievalUsageCollector : IEmbeddingUsageTracker
{
    private readonly AsyncLocal<List<RetrievalUsage>?> _current = new();

    /// <inheritdoc/>
    public ValueTask TrackAsync(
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
        bool isEstimated = false)
    {
        _current.Value?.Add(new RetrievalUsage(tokens, moduleName, model, isEstimated));
        return ValueTask.CompletedTask;
    }

    // The list follows the async flow of the caller, so concurrent requests do not see each other's calls.
    internal List<RetrievalUsage> Collect() => _current.Value = [];
}
