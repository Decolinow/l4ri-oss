namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// A tenant-scoped memory configuration template that can be bound to an agent
/// (<c>AgentDefinition.MemoryPolicyId</c>). When bound, its <see cref="Config"/>
/// overrides the tenant default for tier activation, ranking, reranking, and
/// context auto-injection. Distinct from <c>MemoryGovernancePolicy</c> (retention)
/// and the scoped <c>MemoryRankingPolicy</c>.
/// </summary>
public sealed record MemoryPolicy
{
    /// <summary>Identifier of the template.</summary>
    public required Guid Id { get; init; }
    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }
    /// <summary>Template name.</summary>
    public required string Name { get; init; }
    /// <summary>Description of the template. Empty by default.</summary>
    public string Description { get; init; } = string.Empty;
    /// <summary>The search configuration. Defaults to <see cref="MemoryConfig.CreateDefault"/>.</summary>
    public MemoryConfig Config { get; init; } = MemoryConfig.CreateDefault();
    /// <summary>When the template was last updated (UTC).</summary>
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>Who last updated the template. Default <c>system</c>.</summary>
    public string UpdatedBy { get; init; } = "system";

    /// <summary>Creates a template with a new identifier and the default configuration.</summary>
    public static MemoryPolicy CreateDefault(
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
