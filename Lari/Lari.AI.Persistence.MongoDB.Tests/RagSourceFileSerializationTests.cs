using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>The kept original file survives the BSON mapping of the RAG records, and older documents read without one.</summary>
public sealed class RagSourceFileSerializationTests
{
    public RagSourceFileSerializationTests() => LariMongoSerialization.Configure();

    private static RagDocumentRecord Record()
    {
        var now = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        return new RagDocumentRecord(
            Guid.NewGuid(), "tenant-a", Guid.NewGuid(), "Refunds", "", [], 3, "refunds.pdf", "application/pdf",
            "content", RagDocumentStatus.Ready, [], null, now, now);
    }

    [Fact]
    public void TheSourceFileRoundTrips()
    {
        var file = new RagSourceFile("rev1", "refunds.pdf", "application/pdf", 42);

        var read = BsonSerializer.Deserialize<RagDocumentRecord>((Record() with { SourceFile = file }).ToBsonDocument());

        Assert.Equal(file, read.SourceFile);
    }

    [Fact]
    public void ADocumentStoredBeforeFilesWereKeptHasNone()
    {
        var bson = Record().ToBsonDocument();
        bson.Remove(nameof(RagDocumentRecord.SourceFile));

        Assert.Null(BsonSerializer.Deserialize<RagDocumentRecord>(bson).SourceFile);
    }

    [Fact]
    public void TheCleanupTaskKeepsTheRevisionToDelete()
    {
        var document = new RagCleanupDocument(Guid.NewGuid(), ["a"]) { SourceRevision = "rev1" };

        var read = BsonSerializer.Deserialize<RagCleanupDocument>(document.ToBsonDocument());

        Assert.Equal("rev1", read.SourceRevision);
    }
}
