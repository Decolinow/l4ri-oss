using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Fusion;

/// <summary>
/// Fuses the lists by the weighted sum of the scores of each source, each score taken relative to the best score of its source.
/// </summary>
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

            // Sources answer on incompatible scales (a keyword score is unbounded, a cosine similarity is not), so each score is
            // divided by the best of its source. The ratios between the scores stay: two close results of a short list stay close,
            // which subtracting the lowest score would not do. A source with no positive score has no such ratio and is spread
            // over its range instead.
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

                var normalizedScore = max > 0 ? Math.Clamp(r.Score / max, 0, 1)
                    : range > 0 ? (r.Score - min) / range
                    : 1.0;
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
            // Equal scores: by text before id, because ingesting the same text again gives its chunks new ids.
            .ThenBy(r => r.Content, StringComparer.Ordinal)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(topK)
            .ToArray();

        return fused;
    }
}
