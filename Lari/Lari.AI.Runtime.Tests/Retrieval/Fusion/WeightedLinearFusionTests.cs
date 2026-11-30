using System.Linq;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Fusion;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Fusion;

/// <summary>
/// before this fix, <see cref="WeightedLinearFusion"/>
/// combined raw backend scores using only a rank-position discount
/// (score * (1 - i/count)), not true normalization — a backend returning
/// scores on a different scale (e.g. unbounded BM25-style keyword scores vs.
/// [0, 1] cosine vector scores) could dominate the weighted sum regardless of
/// its configured weight. These tests pin the corrected min-max-normalize-then-weight
/// behavior.
/// </summary>
public sealed class WeightedLinearFusionTests
{
    [Fact]
    public void Fuse_BackendsOnIncompatibleScales_DoesNotLetHighMagnitudeBackendDominateUnweighted()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double>
        {
            ["vector"] = 0.9,
            ["keyword"] = 0.1
        });

        // "keyword" is on a BM25-like unbounded scale (8-15), "vector" is on a
        // [0, 1] cosine scale. Before normalization, keyword's raw magnitude
        // could swamp vector's contribution even at 10x the configured weight.
        var results = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("doc-a", "content-a", 0.95, "vector")],
            ["keyword"] = [new RankedResult("doc-b", "content-b", 12.0, "keyword")]
        }, topK: 5);

        // With a single candidate per backend, each backend's own min == max, so
        // both normalize to 1.0 before weighting: doc-a gets 1.0*0.9 = 0.9,
        // doc-b gets 1.0*0.1 = 0.1. The heavily-weighted vector backend's pick
        // must win despite keyword's much larger raw magnitude.
        Assert.Equal("doc-a", results[0].Id);
        Assert.True(results[0].Score > results[1].Score);
    }

    [Fact]
    public void Fuse_NormalizesEachBackendIndependentlyBeforeWeighting()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double>
        {
            ["vector"] = 0.5,
            ["keyword"] = 0.5
        });

        var results = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] =
            [
                new RankedResult("doc-min", "min", 0.2, "vector"),
                new RankedResult("doc-max", "max", 0.8, "vector")
            ]
        }, topK: 5);

        // Min-max normalization within the single backend: doc-min -> 0.0,
        // doc-max -> 1.0, so doc-max's fused score (0.5) must exceed doc-min's (0.0).
        var min = results.Single(r => r.Id == "doc-min");
        var max = results.Single(r => r.Id == "doc-max");
        Assert.Equal(0.0, min.Score);
        Assert.Equal(0.5, max.Score, precision: 10);
    }

    [Fact]
    public void Fuse_SingleCandidatePerBackend_NormalizesToFullWeight()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 0.75 });

        var results = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("doc-a", "content", 0.01, "vector")]
        }, topK: 5);

        // A backend with exactly one candidate has no range to normalize against;
        // it must not be penalized just because its raw score happens to be low.
        Assert.Equal(0.75, results[0].Score, precision: 10);
    }
}
