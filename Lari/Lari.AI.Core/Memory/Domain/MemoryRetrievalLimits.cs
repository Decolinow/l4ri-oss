namespace Lari.AI.Core.Memory.Domain;

/// <summary>The limits and defaults of memory retrieval, shared by the routes, the validation, the backends and the services so they agree.</summary>
public static class MemoryRetrievalLimits
{
    /// <summary>Most candidates one tier returns for a search (<c>TopKPerBackend</c>).</summary>
    public const int MaxTopKPerBackend = 50;

    /// <summary>Most memories a search returns (<c>FinalTopK</c>, the <c>search_memory</c> limit and the automatic recall).</summary>
    public const int MaxFinalTopK = 20;

    /// <summary>Most candidates the model reranker may see.</summary>
    public const int MaxRerankCandidates = 50;
    /// <summary>Candidates the model reranker sees when the policy sets none.</summary>
    public const int DefaultRerankCandidates = 20;

    /// <summary>How much importance weighs in the ranking when the policy does not say (<c>ImportanceWeight</c>, 0 to 1).</summary>
    public const double DefaultImportanceWeight = 0.1;

    /// <summary>Smallest <c>k</c> of reciprocal rank fusion.</summary>
    public const int MinRrfK = 1;
    /// <summary>Largest <c>k</c> of reciprocal rank fusion.</summary>
    public const int MaxRrfK = 1000;
    /// <summary>The <c>k</c> of reciprocal rank fusion when the policy sets none.</summary>
    public const int DefaultRrfK = 60;

    /// <summary>The token budget of the automatic recall block when the policy sets none.</summary>
    public const int DefaultAutoInjectTokenBudget = 2000;

    /// <summary>The largest token budget a policy may set for the automatic recall block.</summary>
    public const int MaxAutoInjectTokenBudget = 4000;

    /// <summary>A user message shorter than this many characters counts as a follow-up that is searched with the previous message.</summary>
    public const int FollowUpMaxChars = 60;

    /// <summary>Name of the full-text tier in the tier weights.</summary>
    public const string TierFullText = "fulltext";
    /// <summary>Name of the vector tier in the tier weights.</summary>
    public const string TierVector = "vector";
    /// <summary>Name of the graph tier in the tier weights.</summary>
    public const string TierGraph = "graph";

    /// <summary>The tier names a policy may weight.</summary>
    public static IReadOnlyList<string> TierWeightKeys { get; } = [TierFullText, TierVector, TierGraph];

    /// <summary>The fusion weight of each tier when the policy sets none.</summary>
    public static IReadOnlyDictionary<string, double> DefaultWeightedFusionWeights { get; } = new Dictionary<string, double>
    {
        [TierVector] = 0.6,
        [TierFullText] = 0.3,
        [TierGraph] = 0.1
    };
}
