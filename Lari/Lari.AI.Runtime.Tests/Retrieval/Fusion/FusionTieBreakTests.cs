using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Fusion;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Fusion;

public sealed class FusionTieBreakTests
{
    [Fact]
    public void WeightedLinearFusionBreaksEqualScoresByIdWhateverTheInputOrder()
    {
        var fusion = new WeightedLinearFusion();
        var forward = Fuse(fusion, "b", "a", "c");
        var backward = Fuse(fusion, "c", "a", "b");

        Assert.Equal(new[] { "a", "b", "c" }, forward);
        Assert.Equal(forward, backward);
    }

    [Fact]
    public void ReciprocalRankFusionBreaksEqualScoresByIdWhateverTheSourceOrder()
    {
        var fusion = new ReciprocalRankFusion();
        var first = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("z", "z", 1, "vector")],
            ["keyword"] = [new RankedResult("m", "m", 1, "keyword")]
        }).Select(r => r.Id).ToArray();
        var second = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["keyword"] = [new RankedResult("m", "m", 1, "keyword")],
            ["vector"] = [new RankedResult("z", "z", 1, "vector")]
        }).Select(r => r.Id).ToArray();

        Assert.Equal(new[] { "m", "z" }, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void EqualScoresAreOrderedByContentSoNewIdsDoNotChangeTheOrder()
    {
        // Ingesting the same text again gives its chunks new ids; the order of tied results must not follow them.
        foreach (IFusionStrategy fusion in new IFusionStrategy[] { new ReciprocalRankFusion(), new WeightedLinearFusion() })
        {
            foreach (var (first, second) in new[] { ("1", "2"), ("2", "1") })
            {
                // Weighted linear fusion weighs the sources differently, so its tie is between two results of one source.
                var fused = fusion is ReciprocalRankFusion
                    ? fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
                    {
                        ["vector"] = [new RankedResult(first, "beta", 0.5, "vector")],
                        ["keyword"] = [new RankedResult(second, "alpha", 0.5, "keyword")]
                    })
                    : fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
                    {
                        ["vector"] = [new RankedResult(first, "beta", 0.5, "vector"), new RankedResult(second, "alpha", 0.5, "vector")]
                    });

                Assert.Equal(["alpha", "beta"], fused.Select(r => r.Content));
            }
        }
    }

    private static string[] Fuse(IFusionStrategy fusion, params string[] ids)
        => fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = ids.Select(id => new RankedResult(id, id, 0.5, "vector")).ToArray()
        }).Select(r => r.Id).ToArray();
}
