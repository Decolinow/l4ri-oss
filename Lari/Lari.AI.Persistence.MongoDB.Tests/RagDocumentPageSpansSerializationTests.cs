using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Offline checks (no database needed) that the page spans of a RAG document round-trip through the BSON
/// mapping of the catalog and that a row written before the member existed reads back without them.
/// </summary>
public sealed class RagDocumentPageSpansSerializationTests
{
    private static RagDocumentRecord Sample()
    {
        LariMongoSerialization.Configure();
        var now = DateTimeOffset.UtcNow;
        return new RagDocumentRecord(
            Guid.NewGuid(), "tenant-a", Guid.NewGuid(), "Handbook", string.Empty, [], 3, "handbook.pdf",
            "application/pdf", "page one\n\npage two", RagDocumentStatus.Ready, [], null, now, now)
        {
            PageSpans = [new SourceSpan(1, 0, 8), new SourceSpan(2, 8, 18)]
        };
    }

    [Fact]
    public void Bson_RoundTripsThePageSpans()
    {
        var sample = Sample();

        var loaded = BsonSerializer.Deserialize<RagDocumentRecord>(sample.ToBson());

        Assert.Equal(sample.PageSpans, loaded.PageSpans);
    }

    [Fact]
    public void Bson_RowWithoutPageSpansReadsBackWithNone()
    {
        var document = Sample().ToBsonDocument();
        Assert.True(document.Contains(nameof(RagDocumentRecord.PageSpans)));
        document.Remove(nameof(RagDocumentRecord.PageSpans));

        var loaded = BsonSerializer.Deserialize<RagDocumentRecord>(document);

        Assert.Null(loaded.PageSpans);
    }
}
