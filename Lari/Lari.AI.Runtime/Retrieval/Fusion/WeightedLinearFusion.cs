using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Fusion;

/// <summary>Fuses the lists by the weighted sum of the scores of each source.</summary>
public sealed class WeightedLinearFusion : IFusionStrategy
{
    private readonly IReadOnlyDictionary<string, double> _weights;

    /// <inheritdoc />
    public string Name => "WeightedLinearFusion";

    /// <summary>Creates the fusion with a weight per source name.</summary>
    public WeightedLinearFusion(IReadOnlyDictionary<string, double> weights)
    {
        _weights = weights;
    }

    /// <summary>Creates the fusion with the default weights of the vector, keyword and graph sources.</summary>
    public WeightedLinearFusion() : this(new Dictionary<string, double>
    {
        ["vector"] = HybridScoringDefaults.VectorWeight,
        ["keyword"] = HybridScoringDefaults.SecondaryWeight,
        ["graph"] = HybridScoringDefaults.TertiaryWeight
    })
    { }

    /// <inheritdoc />
    public IReadOnlyList<RankedResult> Fuse(
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5)
    {
        var scores = new Dictionary<string, double>();
        var contentById = new Dictionary<string, (string Content, IDictionary<string, object>? Metadata)>();

        foreach (var (strategy, results) in resultsByStrategy)
        {
            if (results.Count == 0)
            {
                continue;
            }

            // A source without a configured weight gets an equal share; with no weights at all that share is 1, not infinity.
            var weight = _weights.GetValueOrDefault(strategy, _weights.Count == 0 ? 1.0 : 1.0 / _weights.Count);

            // min-max normalize each backend's raw
            // scores to [0, 1] before weighting. Backends return incompatible
            // scales (e.g. unbounded BM25-style keyword scores vs. [0, 1] cosine
            // vector scores) — the previous rank-position discount here
            // (score * (1 - i/count)) did not normalize the scale at all, so a
            // high-magnitude backend could dominate the weighted sum regardless
            // of its configured weight.
            var min = results.Min(r => r.Score);
            var max = results.Max(r => r.Score);
            var range = max - min;

            // A source counts a chunk once: the first occurrence is its best rank, a repeated id adds nothing.
            var seenInSource = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in results)
            {
                if (!seenInSource.Add(r.Id))
                {
                    continue;
                }

                var normalizedScore = range > 0 ? (r.Score - min) / range : 1.0;
                var weightedScore = normalizedScore * weight;
                scores.TryGetValue(r.Id, out var existing);
                scores[r.Id] = existing + weightedScore;

                contentById[r.Id] = contentById.TryGetValue(r.Id, out var seen)
                    ? (seen.Content, FusionMetadata.Merge(seen.Metadata, r.Metadata))
                    : (r.Content, r.Metadata);
            }
        }

        var fused = scores
            .Select(kvp =>
            {
                var (content, metadata) = contentById[kvp.Key];
                return new RankedResult(kvp.Key, content, kvp.Value, Name, metadata);
            })
            .OrderByDescending(r => r.Score)
            .Take(topK)
            .ToArray();

        return fused;
    }
}
