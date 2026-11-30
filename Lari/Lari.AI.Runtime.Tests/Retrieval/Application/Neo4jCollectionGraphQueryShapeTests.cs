using Lari.AI.Graph.Neo4j.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>
/// The Cypher the Graph tab depends on, checked without a database: the first load of a collection took seconds on a cold database
/// because the explorer's lookups by tenant and collection had no index (a label scan of every Document and Chunk node), and the
/// per-page counts were found by paging through the whole collection. A live run is covered by the Neo4j contract tests.
/// </summary>
public sealed class Neo4jCollectionGraphQueryShapeTests
{
    private static readonly string[] Indexes = Neo4jGraphDocumentStore.IndexCypher;

    [Theory]
    [InlineData("(d:Document)", "d.tenantId, d.collectionId")]
    [InlineData("(c:Chunk)", "c.tenantId, c.collectionId")]
    [InlineData("(d:Document)", "d.tenantId, d.id")]
    [InlineData("(c:Chunk)", "c.tenantId, c.id")]
    public void EveryLookupTheExplorerAndTheIngestionMakeHasAnIndex(string pattern, string properties)
        => Assert.Contains(Indexes, statement => statement.Contains(pattern, StringComparison.Ordinal)
            && statement.Contains($"({properties})", StringComparison.Ordinal));

    [Fact]
    public void TheIndexesAreCreatedIdempotentlyAndNeverDropAnything()
    {
        Assert.All(Indexes, statement =>
        {
            Assert.StartsWith("CREATE INDEX ", statement, StringComparison.Ordinal);
            Assert.Contains("IF NOT EXISTS", statement, StringComparison.Ordinal);
        });
        Assert.Equal(Indexes.Length, Indexes.Distinct().Count());
    }

    [Fact]
    public void ThePageCountsAreOneLookupByIdScopedToTheTenantAndCollectionWithoutPaging()
    {
        var cypher = Neo4jGraphDocumentStore.DocumentCountsCypher;

        Assert.Contains("MATCH (d:Document {tenantId: $tenantId, collectionId: $collectionId})", cypher, StringComparison.Ordinal);
        Assert.Contains("d.id IN $documentIds", cypher, StringComparison.Ordinal);
        Assert.Contains("{tenantId: $tenantId}", cypher[cypher.IndexOf("OPTIONAL MATCH", StringComparison.Ordinal)..], StringComparison.Ordinal);
        Assert.DoesNotContain("SKIP", cypher, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT", cypher, StringComparison.Ordinal);
    }
}
