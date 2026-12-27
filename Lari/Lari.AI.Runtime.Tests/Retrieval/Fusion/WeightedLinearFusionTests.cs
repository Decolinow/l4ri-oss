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
/// its configured weight. These tests pin the scale: each source is divided by its own best
/// score, then weighted.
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

        // Each score is taken relative to the best of its source: doc-min -> 0.25, doc-max -> 1.0, times the weight.
        var min = results.Single(r => r.Id == "doc-min");
        var max = results.Single(r => r.Id == "doc-max");
        Assert.Equal(0.125, min.Score, precision: 10);
        Assert.Equal(0.5, max.Score, precision: 10);
    }

    [Fact]
    public void Fuse_ShortListWithCloseScores_KeepsThemClose()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 1.0 });

        var results = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("a", "a", 0.81, "vector"), new RankedResult("b", "b", 0.80, "vector")]
        }, topK: 5);

        Assert.Equal(1.0, results[0].Score, precision: 10);
        Assert.Equal(0.80 / 0.81, results[1].Score, precision: 10);
    }

    [Fact]
    public void Fuse_ASourceWithoutAPositiveScoreStaysOrderedWithinZeroAndOne()
    {
        var fusion = new WeightedLinearFusion(new Dictionary<string, double> { ["vector"] = 1.0 });

        var results = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("a", "a", -0.1, "vector"), new RankedResult("b", "b", -0.5, "vector")]
        }, topK: 5);

        Assert.Equal(["a", "b"], results.Select(r => r.Id));
        Assert.All(results, r => Assert.InRange(r.Score, 0, 1));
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
