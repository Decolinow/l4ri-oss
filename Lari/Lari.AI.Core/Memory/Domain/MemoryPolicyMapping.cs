using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// The one place where a <see cref="MemoryConfig"/> (the template shape) and a <see cref="MemoryRankingPolicy"/> (the tenant and
/// agent shape) are converted into each other, so a field added to one cannot be forgotten by a hand-written copy. A test walks the
/// properties of both types.
/// </summary>
public static class MemoryPolicyMapping
{
    /// <summary>The ranking policy the rankers and the recall consume, for a resolved configuration.</summary>
    public static MemoryRankingPolicy ToRankingPolicy(
        this MemoryConfig config, string tenantId, AgentId? agentId, string updatedBy = "resolved")
        => new(
            tenantId,
            agentId,
            config.Strategy,
            config.TopKPerBackend,
            config.FinalTopK,
            config.MinScore,
            config.RecencyHalfLifeHours,
            config.ImportanceWeight,
            config.EnableCrossEncoderRerank,
            config.RerankModelId,
            config.AutoInjectIntoContext,
            config.AutoInjectTokenBudget,
            DateTimeOffset.UtcNow,
            updatedBy,
            config.TierWeights,
            config.RrfK,
            config.RerankCandidates,
            config.AutoInjectUsePreviousMessage,
            config.AutoInjectMinScore);

    /// <summary>Copies every ranking field of <paramref name="policy"/> into <paramref name="config"/>; the active tiers stay as they are.</summary>
    public static MemoryConfig WithRanking(this MemoryConfig config, MemoryRankingPolicy policy)
        => config with
        {
            Strategy = policy.Strategy,
            TopKPerBackend = policy.TopKPerBackend,
            FinalTopK = policy.FinalTopK,
            MinScore = policy.MinScore,
            RecencyHalfLifeHours = policy.RecencyHalfLifeHours,
            ImportanceWeight = policy.ImportanceWeight,
            EnableCrossEncoderRerank = policy.EnableCrossEncoderRerank,
            RerankModelId = policy.RerankModelId,
            AutoInjectIntoContext = policy.AutoInjectIntoContext,
            AutoInjectTokenBudget = policy.AutoInjectTokenBudget,
            TierWeights = policy.TierWeights,
            RrfK = policy.RrfK,
            RerankCandidates = policy.RerankCandidates,
            AutoInjectUsePreviousMessage = policy.AutoInjectUsePreviousMessage,
            AutoInjectMinScore = policy.AutoInjectMinScore
        };

    /// <summary>The configuration a ranking policy describes (active tiers: full text only unless given).</summary>
    public static MemoryConfig ToConfig(this MemoryRankingPolicy policy, IReadOnlyList<MemoryTierKind>? activeTiers = null)
    {
        var config = MemoryConfig.CreateDefault().WithRanking(policy);
        return activeTiers is null ? config : config with { ActiveTiers = activeTiers };
    }
}
