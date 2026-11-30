using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Fusion;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Fusion;

/// <summary>A chunk found by several sources keeps the document keys of every source, whichever source ranks it first.</summary>
public sealed class FusionMetadataMergeTests
{
    private static RankedResult Sparse(string id) => new(id, "text", 1.0, "keyword",
        new Dictionary<string, object> { [RagMetadataKeys.SectionPath] = "A > B" });

    private static RankedResult Rich(string id) => new(id, "text", 0.9, "vector",
        new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = "doc",
            [RagMetadataKeys.Title] = "Title",
            [RagMetadataKeys.FileName] = "a.md",
            [RagMetadataKeys.ChunkIndex] = 3,
            [RagMetadataKeys.SectionPath] = "X"
        });

    public static TheoryData<IFusionStrategy> Strategies => new()
    {
        new ReciprocalRankFusion(),
        new WeightedLinearFusion(),
        new GraphVectorFusion(0.5, 0.5)
    };

    [Theory]
    [MemberData(nameof(Strategies))]
    public void SparseSourceFirst_StillCarriesTheKeysOfTheRichSource(IFusionStrategy fusion)
    {
        var sparseFirst = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["keyword"] = [Sparse("c")],
            ["graph"] = [Sparse("c")],
            ["vector"] = [Rich("c")]
        };

        var metadata = Assert.Single(fusion.Fuse(sparseFirst, 5)).Metadata!;

        Assert.Equal("doc", metadata[RagMetadataKeys.DocumentId]);
        Assert.Equal("Title", metadata[RagMetadataKeys.Title]);
        Assert.Equal("a.md", metadata[RagMetadataKeys.FileName]);
        Assert.Equal(3, metadata[RagMetadataKeys.ChunkIndex]);
        Assert.True(metadata.ContainsKey(RagMetadataKeys.SectionPath));
    }

    [Fact]
    public void Merge_DoesNotChangeItsInputs()
    {
        var sparse = Sparse("c").Metadata!;
        var rich = Rich("c").Metadata!;

        var merged = FusionMetadata.Merge(sparse, rich);

        Assert.NotSame(sparse, merged);
        Assert.Single(sparse);
        Assert.Equal(5, rich.Count);
    }
}
