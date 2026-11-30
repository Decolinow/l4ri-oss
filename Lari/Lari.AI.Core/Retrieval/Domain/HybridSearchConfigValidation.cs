namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The numeric and structural rules of a <see cref="HybridSearchConfig"/>, shared by the collection save and the RAG policy
/// save so both refuse the same values with the same message. <see cref="RerankModelValidation"/> checks the reranker name.
/// </summary>
public static class HybridSearchConfigValidation
{
    /// <summary>The first violated rule as a message, or <c>null</c> when the configuration is acceptable.</summary>
    public static string? Validate(HybridSearchConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.MaxResults is < 1 or > RagSearchLimits.MaxResultsCeiling)
        {
            return $"Hybrid search MaxResults must be between 1 and {RagSearchLimits.MaxResultsCeiling}.";
        }

        // NaN passes a plain "<= 0" test and infinity makes every score infinite or NaN, so both are refused explicitly.
        if (!double.IsFinite(config.RrfK) || config.RrfK <= 0)
        {
            return "Hybrid search RrfK must be greater than 0.";
        }

        if (config.MinScore is { } minScore && !double.IsFinite(minScore))
        {
            return "Hybrid search MinScore must be a finite number.";
        }

        if (!IsWeight(config.WeightVector) || !IsWeight(config.WeightKeyword) || !IsWeight(config.WeightGraph))
        {
            return "Hybrid search weights must not be negative.";
        }

        if (!config.VectorEnabled && !config.KeywordEnabled && !config.GraphEnabled)
        {
            return "Enable at least one search source.";
        }

        // GraphVector blends the vector and the graph source only; with both weights at 0 it has nothing to weigh and every search would fail.
        if (config.FusionType == FusionStrategyKind.GraphVector && config.WeightVector + config.WeightGraph <= 0)
        {
            return "Hybrid search with GraphVector fusion needs a vector or graph weight above 0.";
        }

        return null;
    }

    private static bool IsWeight(double value) => double.IsFinite(value) && value >= 0;
}
