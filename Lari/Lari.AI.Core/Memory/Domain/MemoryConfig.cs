using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Memory.Domain;

/// <summary>
/// Reusable memory search configuration carried by a <see cref="MemoryPolicy"/>
/// template. Mirrors <c>MemoryRankingPolicy</c> without tenant/agent scoping so
/// it can be shared across agents; see
/// See the memory configuration guide.
/// </summary>
public sealed record MemoryConfig
{
    /// <summary>The memory tiers that are searched. Defaults to the full-text tier only.</summary>
    public IReadOnlyList<MemoryTierKind> ActiveTiers { get; init; } =
    [
        MemoryTierKind.FullText
    ];
    /// <summary>
    /// How the results of the tiers are combined into one ranking. Defaults to <see cref="MemoryRankingStrategyKind.ScoreMerge"/>.
    /// </summary>
    public MemoryRankingStrategyKind Strategy { get; init; } = MemoryRankingStrategyKind.ScoreMerge;
    /// <summary>
    /// Most candidates each tier returns (at most <see cref="MemoryRetrievalLimits.MaxTopKPerBackend"/>). Default 20.
    /// </summary>
    public int TopKPerBackend { get; init; } = 20;
    /// <summary>
    /// Most memories a search returns (at most <see cref="MemoryRetrievalLimits.MaxFinalTopK"/>). Default 5.
    /// </summary>
    public int FinalTopK { get; init; } = 5;
    /// <summary>Memories scoring below this are dropped; <c>null</c> keeps every candidate.</summary>
    public double? MinScore { get; init; }
    /// <summary>
    /// Half-life, in hours, of the recency boost used by the <c>RecencyImportance</c> strategy. Default 0, which turns the recency boost off.
    /// </summary>
    public double RecencyHalfLifeHours { get; init; }
    /// <summary>
    /// Share, from 0 to 1, of the recency/importance boost that comes from the importance of the memory (scale 1 to 5, normalised as
    /// <c>(importance - 1) / 4</c>); the rest of the boost comes from recency (<c>RecencyImportance</c> strategy). Every other strategy
    /// uses it to order the results, more important memories first, without changing their scores. Default
    /// <see cref="MemoryRetrievalLimits.DefaultImportanceWeight"/>; 0 ignores importance.
    /// </summary>
    public double ImportanceWeight { get; init; } = MemoryRetrievalLimits.DefaultImportanceWeight;
    /// <summary>
    /// Whether a model reranks the best candidates (see <see cref="RerankCandidates"/>). Default <c>false</c>.
    /// </summary>
    public bool EnableCrossEncoderRerank { get; init; }
    /// <summary>The model that reranks; <c>null</c> uses the default chat model.</summary>
    public string? RerankModelId { get; init; }
    /// <summary>
    /// Whether the best memories are added to the prompt automatically before the model answers. Default <c>false</c>.
    /// </summary>
    public bool AutoInjectIntoContext { get; init; }
    /// <summary>
    /// Token budget of the automatically added memories; <c>null</c> is <see cref="MemoryRetrievalLimits.DefaultAutoInjectTokenBudget"/> (at most <see cref="MemoryRetrievalLimits.MaxAutoInjectTokenBudget"/>).
    /// </summary>
    public int? AutoInjectTokenBudget { get; init; }

    /// <summary>Weight of each tier (<c>fulltext</c>, <c>vector</c>, <c>graph</c>) in the two fusion strategies; null uses the defaults.</summary>
    public IReadOnlyDictionary<string, double>? TierWeights { get; init; }

    /// <summary>The <c>k</c> of reciprocal rank fusion; null is <see cref="MemoryRetrievalLimits.DefaultRrfK"/>.</summary>
    public int? RrfK { get; init; }

    /// <summary>How many of the best candidates the model reranker sees; null is <see cref="MemoryRetrievalLimits.DefaultRerankCandidates"/>.</summary>
    public int? RerankCandidates { get; init; }

    /// <summary>
    /// Whether a short follow-up message is searched together with the previous user message when the memory is injected
    /// automatically (see <see cref="MemoryRetrievalLimits.FollowUpMaxChars"/>).
    /// </summary>
    public bool AutoInjectUsePreviousMessage { get; init; } = true;

    /// <summary>
    /// The score a memory must reach to be added to the prompt automatically; <c>null</c> adds whatever the search returns. A search
    /// the agent asks for is not affected. It is compared with the score the search returns, which is small under rank fusion.
    /// </summary>
    public double? AutoInjectMinScore { get; init; }

    /// <summary>
    /// The default configuration: full-text tier, score merge, 20 candidates per tier, 5 results, no reranking and no automatic injection.
    /// </summary>
    public static MemoryConfig CreateDefault() => new();
}
