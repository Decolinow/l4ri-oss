using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// The memory policy of a tenant (or of one agent): whether durable memory is on and the retention period. The tenant row also
/// carries <see cref="GraphExtraction"/> (the tenant choices for the memory graph extraction) and <see cref="Embedding"/> (the embedding of
/// the vector tier); an agent-scoped row never does.
/// </summary>
public sealed record MemoryGovernancePolicy(
    string TenantId,
    AgentId? AgentId,
    bool IsEnabled,
    TimeSpan? RetentionPeriod,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    MemoryGraphExtractionPolicy? GraphExtraction = null,
    Lari.AI.Core.Memory.Vector.MemoryEmbeddingPolicy? Embedding = null)
{
    /// <summary>The default policy of a tenant: memory on, no retention period, updated by <c>system</c>.</summary>
    public static MemoryGovernancePolicy CreateDefault(string tenantId)
        => new(
            tenantId,
            AgentId: null,
            IsEnabled: true,
            RetentionPeriod: null,
            UpdatedAt: DateTimeOffset.UtcNow,
            UpdatedBy: "system");
}
