using Lari.AI.VectorStorage.Qdrant.Storage;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests.Utilities.Domain;

public class QdrantPointIdMappingTests
{
    [Fact]
    public void ToPointId_GuidString_MapsToTheSameUuid()
    {
        var id = Guid.CreateVersion7().ToString();

        var pointId = QdrantVectorStore.ToPointId(id);

        Assert.Equal(id, pointId.Uuid);
    }

    [Fact]
    public void ToPointId_NonGuidString_IsDeterministicAcrossCalls()
    {
        // Simulates the real bug: Upsert and Delete are called independently
        // (potentially in different processes/after a restart), so the
        // mapping must be a pure function of the id rather than depend on
        // process-local state like string.GetHashCode().
        const string id = "user-provided-key-123";

        var first = QdrantVectorStore.ToPointId(id);
        var second = QdrantVectorStore.ToPointId(id);

        Assert.Equal(first.Uuid, second.Uuid);
        Assert.True(Guid.TryParse(first.Uuid, out _));
    }

    [Fact]
    public void ToPointId_DifferentNonGuidStrings_MapToDifferentIds()
    {
        var a = QdrantVectorStore.ToPointId("record-a");
        var b = QdrantVectorStore.ToPointId("record-b");

        Assert.NotEqual(a.Uuid, b.Uuid);
    }

    [Fact]
    public void FromPointId_UuidPointId_ReturnsTheUuidString()
    {
        // Regression test: PointId.ToString() renders the protobuf oneof
        // wrapper (e.g. `{ "uuid": "..." }`), not the id value — using it
        // directly silently corrupted every VectorSearchResult.Id returned
        // by QdrantVectorStore.SearchAsync.
        var id = Guid.CreateVersion7().ToString();
        var pointId = QdrantVectorStore.ToPointId(id);

        var extracted = QdrantVectorStore.FromPointId(pointId);

        Assert.Equal(id, extracted);
        Assert.DoesNotContain("uuid", extracted, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToPointId_ThenFromPointId_RoundTripsForAnyId()
    {
        var extracted = QdrantVectorStore.FromPointId(QdrantVectorStore.ToPointId("non-guid-key"));

        Assert.True(Guid.TryParse(extracted, out _));
    }
}
