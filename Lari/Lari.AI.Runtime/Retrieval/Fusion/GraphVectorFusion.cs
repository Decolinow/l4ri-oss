using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Fusion;

/// <summary>
/// Opt-in fusion of vector and graph candidates (<see cref="FusionStrategyKind.GraphVector"/>). Each source is min-max normalized to [0, 1] on its own, so a graph hit count and a
/// cosine similarity are comparable; the sources are combined with their configured weights, renormalized over the sources that
/// actually returned candidates, and a chunk found by both sources gets <see cref="AgreementBonus"/>. When one source is empty the
/// other decides alone, so a graph outage degrades to plain vector ranking. Ties break by vector rank, then graph rank, then id.
/// </summary>
public sealed class GraphVectorFusion : IFusionStrategy
{
    /// <summary>Added to a candidate present in both sources; small enough that it reorders near-ties without overriding a clear gap.</summary>
    public const double AgreementBonus = 0.10;

    private const string Vector = "vector";
    private const string Graph = "graph";

    private readonly double _vectorWeight;
    private readonly double _graphWeight;

    /// <inheritdoc />
    public string Name => "GraphVectorFusion";

    /// <summary>
    /// Creates the fusion with the weights of the vector and graph sources. Throws when a weight is negative or both are zero.
    /// </summary>
    public GraphVectorFusion(double vectorWeight, double graphWeight)
    {
        if (vectorWeight < 0 || graphWeight < 0 || vectorWeight + graphWeight <= 0)
        {
            throw new ArgumentException("Fusion weights must be non-negative and not both zero.");
        }

        _vectorWeight = vectorWeight;
        _graphWeight = graphWeight;
    }

    /// <inheritdoc />
    public IReadOnlyList<RankedResult> Fuse(
        IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> resultsByStrategy,
        int topK = 5)
    {
        var vector = resultsByStrategy.GetValueOrDefault(Vector) ?? [];
        var graph = resultsByStrategy.GetValueOrDefault(Graph) ?? [];

        var vectorShare = vector.Count > 0 ? _vectorWeight : 0;
        var graphShare = graph.Count > 0 ? _graphWeight : 0;
        var total = vectorShare + graphShare;
        if (total <= 0)
        {
            // Only zero-weight sources returned candidates: keep them rather than silently dropping everything.
            vectorShare = vector.Count > 0 ? 1 : 0;
            graphShare = graph.Count > 0 ? 1 : 0;
            total = vectorShare + graphShare;
            if (total <= 0)
            {
                return [];
            }
        }

        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        Accumulate(candidates, vector, vectorShare / total, isVector: true);
        Accumulate(candidates, graph, graphShare / total, isVector: false);

        return candidates.Values
            .Select(candidate => (Candidate: candidate, Score: candidate.Score + (candidate.InBoth ? AgreementBonus : 0)))
            .OrderByDescending(entry => entry.Score)
            .ThenBy(entry => entry.Candidate.VectorRank)
            .ThenBy(entry => entry.Candidate.GraphRank)
            .ThenBy(entry => entry.Candidate.Result.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, topK))
            .Select(entry => new RankedResult(
                entry.Candidate.Result.Id,
                entry.Candidate.Result.Content,
                entry.Score,
                Name,
                entry.Candidate.Result.Metadata))
            .ToArray();
    }

    private static void Accumulate(
        Dictionary<string, Candidate> candidates,
        IReadOnlyList<RankedResult> source,
        double share,
        bool isVector)
    {
        if (source.Count == 0 || share <= 0)
        {
            return;
        }

        var min = source.Min(result => result.Score);
        var max = source.Max(result => result.Score);
        var range = max - min;

        // Results are processed in the order the source ranked them, so the first occurrence of an id is its best rank.
        var rank = 0;
        foreach (var result in source)
        {
            var normalized = range > 0 ? (result.Score - min) / range : 1.0;
            if (!candidates.TryGetValue(result.Id, out var candidate))
            {
                candidate = new Candidate(result);
                candidates[result.Id] = candidate;
            }
            else
            {
                candidate.Result = candidate.Result with { Metadata = FusionMetadata.Merge(candidate.Result.Metadata, result.Metadata) };
            }

            if (isVector)
            {
                if (candidate.VectorRank == int.MaxValue)
                {
                    candidate.VectorRank = rank;
                    candidate.Score += normalized * share;
                }
            }
            else if (candidate.GraphRank == int.MaxValue)
            {
                candidate.GraphRank = rank;
                candidate.Score += normalized * share;
            }

            rank++;
        }
    }

    private sealed class Candidate(RankedResult result)
    {
        public RankedResult Result { get; set; } = result;

        public double Score { get; set; }

        public int VectorRank { get; set; } = int.MaxValue;

        public int GraphRank { get; set; } = int.MaxValue;

        public bool InBoth => VectorRank != int.MaxValue && GraphRank != int.MaxValue;
    }
}
