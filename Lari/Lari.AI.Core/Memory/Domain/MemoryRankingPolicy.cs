using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>How the results of the memory tiers are combined into one ranking.</summary>
public enum MemoryRankingStrategyKind
{
    /// <summary>Merges the candidates of all tiers and sorts by score.</summary>
    ScoreMerge,
    /// <summary>
    /// Boosts the score by the memory's recency and importance (see <see cref="MemoryConfig.ImportanceWeight"/>).
    /// </summary>
    RecencyImportance,
    /// <summary>Combines the tiers with a weighted sum of their scores.</summary>
    WeightedFusion,
    /// <summary>Combines the tiers by reciprocal rank fusion.</summary>
    ReciprocalRankFusion,
    /// <summary>Ranks by score with a boost from the memory graph.</summary>
    GraphBoosted
}

/// <param name="ImportanceWeight">Share, from 0 to 1, of the recency/importance boost that comes from importance (scale 1 to 5, normalised as (importance - 1) / 4); the rest comes from recency. Used by the RecencyImportance strategy only; the vector tier does not count importance.</param>
public sealed record MemoryRankingPolicy(
    string TenantId,
    AgentId? AgentId,
    MemoryRankingStrategyKind Strategy,
    int TopKPerBackend,
    int FinalTopK,
    double? MinScore,
    double RecencyHalfLifeHours,
    double ImportanceWeight,
    bool EnableCrossEncoderRerank,
    string? RerankModelId,
    bool AutoInjectIntoContext,
    int? AutoInjectTokenBudget,
    DateTimeOffset UpdatedAt,
    string UpdatedBy,
    IReadOnlyDictionary<string, double>? TierWeights = null,
    int? RrfK = null,
    int? RerankCandidates = null,
    bool AutoInjectUsePreviousMessage = true)
{
    /// <summary>
    /// The default policy of a tenant: the same values as <see cref="MemoryConfig.CreateDefault"/>.
    /// </summary>
    public static MemoryRankingPolicy CreateDefault(string tenantId) => new(
        tenantId,
        AgentId: null,
        Strategy: MemoryRankingStrategyKind.ScoreMerge,
        TopKPerBackend: 20,
        FinalTopK: 5,
        MinScore: null,
        RecencyHalfLifeHours: 0,
        ImportanceWeight: 0,
        EnableCrossEncoderRerank: false,
        RerankModelId: null,
        AutoInjectIntoContext: false,
        AutoInjectTokenBudget: null,
        UpdatedAt: DateTimeOffset.UtcNow,
        UpdatedBy: "system",
        TierWeights: null,
        RrfK: null,
        RerankCandidates: null,
        AutoInjectUsePreviousMessage: true);
}
