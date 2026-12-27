namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A tenant-scoped RAG configuration template that can be bound to an agent
/// (<c>AgentDefinition.RagPolicyId</c>). When bound, the policy's
/// <see cref="HybridSearchConfig"/> and <see cref="QueryLogEnabled"/> override
/// the collection-level settings and the module-derived defaults.
/// <see cref="Chunking"/> is an ingestion default: the admin upload, preview and
/// import routes apply it when a <c>policyId</c> is sent (explicit request
/// fields win, then this value, then the route default). It does not bind to
/// collections or agents.
/// </summary>
public sealed record RagPolicy
{
    /// <summary>Identifier of the policy.</summary>
    public required Guid Id { get; init; }
    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>Policy name.</summary>
    public required string Name { get; init; }
    /// <summary>Description of the policy. Empty by default.</summary>
    public string Description { get; init; } = string.Empty;
    /// <summary>
    /// Hybrid search settings (strategies, fusion, reranking). Defaults to <see cref="HybridSearchConfig.CreateDefault"/>.
    /// </summary>
    public HybridSearchConfig HybridSearch { get; init; } = HybridSearchConfig.CreateDefault();
    /// <summary>
    /// Chunking applied when a collection using the policy ingests documents; <c>null</c> uses the default chunking.
    /// </summary>
    public ChunkingOptions? Chunking { get; init; }
    /// <summary>Whether searches are written to the query log. Default <c>true</c>.</summary>
    public bool QueryLogEnabled { get; init; } = true;
    /// <summary>
    /// Whether this is the search rule of the tenant: it applies to a search whose agent has no rule of its own, on a collection
    /// without its own settings. At most one policy of a tenant has it. Default <c>false</c>.
    /// </summary>
    public bool IsTenantDefault { get; init; }
    /// <summary>When the policy was last updated (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Who last updated the policy. Default <c>system</c>.</summary>
    public string UpdatedBy { get; init; } = "system";

    /// <summary>Creates a policy with a new identifier and the default hybrid search settings.</summary>
    public static RagPolicy CreateDefault(
        string tenantId,
        string name,
        string? description = null,
        string updatedBy = "system") =>
        new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = name,
            Description = description ?? string.Empty,
            UpdatedAt = DateTimeOffset.UtcNow,
            UpdatedBy = updatedBy
        };
}
