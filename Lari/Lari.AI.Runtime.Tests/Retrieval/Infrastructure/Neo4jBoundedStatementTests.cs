using Lari.AI.Graph.Neo4j.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Infrastructure;

/// <summary>
/// The statements the Neo4j adapters send, over a recording driver: how the keyword search is scoped, how orphan entities are removed and
/// how the memory graph pages and deletes. No server is used, so the behaviour of the database itself is not covered here.
/// </summary>
public sealed class Neo4jBoundedStatementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string Index, string Query)> SearchAsync(RecordingNeo4j neo4j, string collection = "docs")
    {
        await new Neo4jKeywordRetrievalBackend(neo4j.Driver).SearchAsync(collection, "Refund policy", 5, Ct);
        var search = neo4j.Statements.Last(statement => statement.Query.Contains("queryNodes", StringComparison.Ordinal));
        return ((string)Value(search.Parameters, "indexName")!, (string)Value(search.Parameters, "query")!);
    }

    private static object? Value(object? parameters, string name)
        => parameters is IDictionary<string, object?> map ? map[name] : parameters!.GetType().GetProperty(name)!.GetValue(parameters);

    private static Func<string, IReadOnlyList<Dictionary<string, object>>> Indexes(params (string Name, string State)[] indexes)
        => query => query.Contains("SHOW FULLTEXT INDEXES", StringComparison.Ordinal)
            ? indexes.Select(index => new Dictionary<string, object> { ["name"] = index.Name, ["state"] = index.State }).ToList()
            : [];

    [Fact]
    public async Task TheKeywordSearchAsksTheIndexForTheCollectionItself()
    {
        var neo4j = new RecordingNeo4j { Rows = Indexes(("keywordChunkContentByCollection", "ONLINE")) };

        var (index, query) = await SearchAsync(neo4j, "team\"a\\docs");

        Assert.Equal("keywordChunkContentByCollection", index);
        Assert.Equal("+collectionName:\"team\\\"a\\\\docs\"^0 +content:(refund policy)", query);
        Assert.Contains(neo4j.Statements, statement => statement.Query.Contains("ON EACH [n.content, n.title, n.sectionPath, n.collectionName]", StringComparison.Ordinal));
        Assert.Contains(neo4j.Statements, statement => statement.Query.Contains("node.collectionName = $collectionName", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhileTheScopedIndexIsStillBeingBuiltTheEarlierIndexAnswers()
    {
        var neo4j = new RecordingNeo4j
        {
            Rows = Indexes(("keywordChunkContentByCollection", "POPULATING"), ("keywordChunkContent", "ONLINE"))
        };

        var (index, query) = await SearchAsync(neo4j);

        Assert.Equal("keywordChunkContent", index);
        Assert.Equal("refund policy", query);
    }

    [Fact]
    public async Task TheCurrentIndexIsAskedForTheTextTheTitleAndTheSectionOfOneCollection()
    {
        var neo4j = new RecordingNeo4j { Rows = Indexes(("keywordChunkText_standard_folding", "ONLINE")) };

        var (index, query) = await SearchAsync(neo4j);

        Assert.Equal("keywordChunkText_standard_folding", index);
        Assert.EndsWith(
            "^0 +(content:(refund policy) title:(refund policy)^0.5 sectionPath:(refund policy)^0.5)", query, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("standard'}} MATCH (n) DELETE n //")]
    public void AnAnalyzerNameThatIsNotANameIsRefused(string analyzer)
        => Assert.Throws<ArgumentException>(() => new Neo4jKeywordRetrievalBackend(new RecordingNeo4j().Driver, analyzer));

    [Fact]
    public async Task WithoutAnEarlierIndexTheSearchWaitsForTheCurrentOne()
    {
        var neo4j = new RecordingNeo4j { Rows = Indexes(("keywordChunkText_standard_folding", "POPULATING")) };

        var (index, _) = await SearchAsync(neo4j);

        Assert.Equal("keywordChunkText_standard_folding", index);
        Assert.Contains(neo4j.Statements, statement => statement.Query.Contains("db.awaitIndex", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheMemoryGraphRunsNothingForACancelledRequest()
    {
        var neo4j = new RecordingNeo4j();
        var store = new Neo4jMemoryGraphStore(neo4j.Driver);
        await store.ListUserIdsAsync("t", 10, null, Ct);
        var before = neo4j.Statements.Count;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LoadUserAsync("t", "u", 10, cancelled.Token));

        Assert.Equal(before, neo4j.Statements.Count);
    }

    [Fact]
    public async Task AnOrphanEntityIsLockedBeforeItIsFoundToHaveNoMention()
    {
        var neo4j = new RecordingNeo4j
        {
            Rows = query => query.Contains("RETURN e.id AS id", StringComparison.Ordinal) ? [new() { ["id"] = "e1" }]
                : query.Contains("AS removed", StringComparison.Ordinal) ? [new() { ["removed"] = 1L }]
                : []
        };

        await new Neo4jMemoryGraphStore(neo4j.Driver).DeleteMemoryAsync("t", "u", "m1", Ct);

        var orphans = Assert.Single(neo4j.Statements, statement => statement.Query.Contains("NOT ()-[:MG_MENTIONS]->(e)", StringComparison.Ordinal)).Query;
        var locked = orphans.IndexOf("SET e.", StringComparison.Ordinal);
        Assert.InRange(locked, 0, orphans.IndexOf("NOT ()-[:MG_MENTIONS]->(e)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheUserListPagesTheUsersBeforeItReadsTheirMemories()
    {
        var neo4j = new RecordingNeo4j();

        await new Neo4jMemoryGraphStore(neo4j.Driver).ListUsersAsync("t", null, 25, 50, Ct);

        var list = Assert.Single(neo4j.Statements, statement => statement.Query.Contains("collect(", StringComparison.Ordinal)).Query;
        Assert.InRange(list.IndexOf("LIMIT $limit", StringComparison.Ordinal), 0, list.IndexOf("collect(", StringComparison.Ordinal));
        Assert.InRange(list.IndexOf("SKIP $offset", StringComparison.Ordinal), 0, list.IndexOf("collect(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErasingAUserOrATenantDeletesInBatches(bool tenant)
    {
        var memoryBatches = new Queue<long>([1_000, 1_000, 7]);
        var entityBatches = new Queue<long>([1_000, 0]);
        var neo4j = new RecordingNeo4j();
        neo4j.Rows = query => !query.Contains("AS removed", StringComparison.Ordinal) ? []
            : [new() { ["removed"] = query.Contains(":MgMemory", StringComparison.Ordinal) ? memoryBatches.Dequeue() : entityBatches.Dequeue() }];
        var store = new Neo4jMemoryGraphStore(neo4j.Driver);

        var removed = tenant ? await store.DeleteTenantAsync("t", Ct) : await store.DeleteUserAsync("t", "u", Ct);

        Assert.Equal(2_007, removed);
        Assert.Equal(5, neo4j.WriteTransactions);
        Assert.All(neo4j.Statements.Where(statement => statement.Query.Contains("DETACH DELETE", StringComparison.Ordinal)),
            statement => Assert.Contains("LIMIT $batch", statement.Query));
    }
}
