using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Fusion;

/// <summary>
/// Reciprocal rank fusion: the score of a result is the sum of 1/(k + rank) over the lists that contain it, with rank counted from 1.
/// </summary>
public sealed class ReciprocalRankFusion : IFusionStrategy
{
    private const double DefaultK = 60.0;
    private readonly double _k;

    /// <inheritdoc />
    public string Name => "ReciprocalRankFusion";

    /// <summary>Creates the fusion; <paramref name="k"/> defaults to 60.</summary>
    public ReciprocalRankFusion(double k = DefaultK)
    {
        _k = k;
    }

    /// <inheritdoc />
    public IReadOnlyList<RankedResult> Fuse(
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5)
    {
        var scores = new Dictionary<string, double>();
        var contentById = new Dictionary<string, (string Content, IDictionary<string, object>? Metadata)>();

        foreach (var (strategy, results) in resultsByStrategy)
        {
            // A source ranks a chunk once: its first (best) position counts, a repeated id adds nothing.
            var seenInSource = new HashSet<string>(StringComparer.Ordinal);
            for (int rank = 0; rank < results.Count; rank++)
            {
                var id = results[rank].Id;
                if (!seenInSource.Add(id))
                {
                    continue;
                }

                var rrfScore = 1.0 / (_k + rank + 1);
                scores.TryGetValue(id, out var existing);
                scores[id] = existing + rrfScore;
                
                contentById[id] = contentById.TryGetValue(id, out var seen)
                    ? (seen.Content, FusionMetadata.Merge(seen.Metadata, results[rank].Metadata))
                    : (results[rank].Content, results[rank].Metadata);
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
