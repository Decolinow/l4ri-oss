using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Distribution.Retrieval.Tests.Infrastructure;

internal sealed class FakeUsageTracker : IEmbeddingUsageTracker
{
    public List<(EmbeddingUsagePurpose Purpose, string TenantId, int Tokens, string? Module, string? Model, string? Collection)> Calls { get; } = [];

    public ValueTask TrackAsync(
        EmbeddingUsagePurpose purpose, string tenantId, int tokens, string? moduleName = null, string? model = null,
        string? userId = null, string? sessionId = null, string? runId = null, string? agentId = null,
        string? collectionName = null, CancellationToken cancellationToken = default, bool isEstimated = false)
    {
        Calls.Add((purpose, tenantId, tokens, moduleName, model, collectionName));
        return ValueTask.CompletedTask;
    }
}
