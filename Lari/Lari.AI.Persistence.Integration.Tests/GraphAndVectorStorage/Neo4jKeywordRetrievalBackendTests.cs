using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="Neo4jKeywordRetrievalBackend"/> against a real
/// Neo4j instance — skips when one isn't reachable.
/// </summary>
public sealed class Neo4jKeywordRetrievalBackendTests : IAsyncLifetime
{
    private IDriver? _driver;
    private Neo4jKeywordRetrievalBackend? _backend;
    private const string CollectionName = "test-collection";

    public async ValueTask InitializeAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is not null)
        {
            _backend = new Neo4jKeywordRetrievalBackend(_driver);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver is not null)
        {
            await using var session = _driver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (k:KeywordChunk {collectionName: $collectionName}) DETACH DELETE k",
                    new { collectionName = CollectionName });
                return true;
            });
            await _driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task Search_IgnoresAccentsAndCaseOfTheTextAndOfTheQuery()
    {
        var backend = RequireBackend();
        var ct = TestContext.Current.CancellationToken;

        await backend.IndexAsync(CollectionName, "accented", "Pol\u00edtica de F\u00c9RIAS da equipe.", null, ct);

        Assert.Equal("accented", Assert.Single(await backend.SearchAsync(CollectionName, "politica ferias", 10, ct)).Id);
        Assert.Equal("accented", Assert.Single(await backend.SearchAsync(CollectionName, "POL\u00cdTICA", 10, ct)).Id);
    }

    [Fact]
    public async Task Search_FindsAWordOfTheTitleOrOfTheSectionPath()
    {
        var backend = RequireBackend();
        var ct = TestContext.Current.CancellationToken;

        await backend.IndexAsync(CollectionName, "titled", "Thirty days a year.", new Dictionary<string, object>
        {
            [RagMetadataKeys.Title] = "Vacation handbook",
            [RagMetadataKeys.SectionPath] = "Benefits > Sabbatical",
        }, ct);

        Assert.Single(await backend.SearchAsync(CollectionName, "vacation", 10, ct));
        Assert.Single(await backend.SearchAsync(CollectionName, "sabbatical", 10, ct));
    }

    [Fact]
    public async Task IndexBatch_WritesEveryChunkAndReplacesAnExistingOne()
    {
        IKeywordRetrievalBackend backend = RequireBackend();
        var ct = TestContext.Current.CancellationToken;
        await backend.IndexAsync(CollectionName, "b-0", "old walrus", null, ct);

        await backend.IndexBatchAsync(
            CollectionName,
            [.. Enumerable.Range(0, 150).Select(index => new KeywordIndexEntry(
                $"b-{index}",
                $"pelican number {index}",
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "batch-doc", [RagMetadataKeys.ChunkIndex] = index }))],
            ct);

        Assert.Equal(150, (await backend.SearchAsync(CollectionName, "pelican", 500, ct)).Count);
        Assert.Empty(await backend.SearchAsync(CollectionName, "walrus", 10, ct));
        await backend.DeleteByDocumentAsync(CollectionName, "batch-doc", ct);
        Assert.Empty(await backend.SearchAsync(CollectionName, "pelican", 500, ct));
    }

    [Fact]
    public async Task FirstUse_CreatesTheChunkKeyConstraintAndTheDocumentIndex()
    {
        var backend = RequireBackend();
        var ct = TestContext.Current.CancellationToken;

        await backend.IndexAsync(CollectionName, "schema", "schema probe", null, ct);

        await using var session = _driver!.AsyncSession();
        var constraints = await (await session.RunAsync(
            "SHOW CONSTRAINTS YIELD name, type, labelsOrTypes, properties WHERE 'KeywordChunk' IN labelsOrTypes RETURN properties"))
            .ToListAsync(ct);
        Assert.Contains(constraints, record => record["properties"].As<List<string>>().SequenceEqual(["collectionName", "chunkId"]));
        var indexes = await (await session.RunAsync(
            "SHOW INDEXES YIELD labelsOrTypes, properties WHERE labelsOrTypes = ['KeywordChunk'] RETURN properties"))
            .ToListAsync(ct);
        Assert.Contains(indexes, record => record["properties"].As<List<string>>().SequenceEqual(["collectionName", "documentId"]));
    }

    private Neo4jKeywordRetrievalBackend RequireBackend()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        return _backend;
    }

    [Fact]
    public async Task IndexThenSearch_ReturnsResultsWithBm25Score()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        await _backend.IndexAsync(CollectionName, "chunk-1",
            "Microsoft Azure provides cloud computing services for businesses.",
            new Dictionary<string, object>
            {
                [RagMetadataKeys.DocumentId] = "doc-1",
                [RagMetadataKeys.ChunkIndex] = 0
            }, ct);

        await _backend.IndexAsync(CollectionName, "chunk-2",
            "AWS offers similar cloud services with different pricing models.",
            new Dictionary<string, object>
            {
                [RagMetadataKeys.DocumentId] = "doc-1",
                [RagMetadataKeys.ChunkIndex] = 1
            }, ct);

        await _backend.IndexAsync(CollectionName, "chunk-3",
            "The weather today is sunny and warm.",
            new Dictionary<string, object>
            {
                [RagMetadataKeys.DocumentId] = "doc-2",
                [RagMetadataKeys.ChunkIndex] = 0
            }, ct);

        var results = await _backend.SearchAsync(CollectionName, "cloud services", 10, ct);

        Assert.NotEmpty(results);
        Assert.All(results, r =>
        {
            Assert.True(r.Score > 0);
            Assert.Equal("keyword", r.Strategy);
            Assert.False(string.IsNullOrWhiteSpace(r.Content));
        });

        var topResult = results[0];
        Assert.Contains("cloud", topResult.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Search_ScopedToCollectionName()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        await _backend.IndexAsync("collection-a", "a-1",
            "Azure cloud platform documentation.", null, ct);
        await _backend.IndexAsync("collection-b", "b-1",
            "Azure cloud platform documentation.", null, ct);

        var resultsA = await _backend.SearchAsync("collection-a", "Azure", 10, ct);
        var resultsB = await _backend.SearchAsync("collection-b", "Azure", 10, ct);

        Assert.Single(resultsA);
        Assert.Single(resultsB);
        Assert.Equal("a-1", resultsA[0].Id);
        Assert.Equal("b-1", resultsB[0].Id);
    }

    [Fact]
    public async Task Search_WithADocumentFilter_ReturnsThatDocumentsChunksEvenWhenOthersRankHigher()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 6; i++)
        {
            await _backend.IndexAsync(CollectionName, $"d1-{i}", "Azure cloud pricing details.",
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d1", [RagMetadataKeys.ChunkIndex] = i }, ct);
        }

        await _backend.IndexAsync(CollectionName, "d2-0", "Azure storage.",
            new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d2", [RagMetadataKeys.ChunkIndex] = 0 }, ct);

        var unfiltered = await _backend.SearchAsync(CollectionName, "Azure cloud pricing", 5, ct);
        var filtered = await _backend.SearchAsync(CollectionName, "Azure cloud pricing", 5, "d2", ct);

        Assert.DoesNotContain(unfiltered, r => r.Id == "d2-0");
        Assert.Equal("d2-0", Assert.Single(filtered).Id);
    }

    [Theory]
    [InlineData("C++ (v2)?")]
    [InlineData("content:secret")]
    [InlineData("\"unbalanced")]
    [InlineData("a AND")]
    [InlineData("~")]
    [InlineData("foo/bar")]
    public async Task Search_WithLuceneSpecialCharacters_DoesNotThrowAndStillMatches(string query)
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        await _backend.IndexAsync(CollectionName, "lucene-1", "secret unbalanced foo", null, ct);

        var results = await _backend.SearchAsync(CollectionName, query, 10, ct);

        Assert.All(results, r => Assert.Equal("lucene-1", r.Id));
    }

    [Fact]
    public async Task KeywordReadsAndWrites_WithAnAlreadyCancelledToken_Throw()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _backend.SearchAsync(CollectionName, "azure", 5, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _backend.IndexAsync(CollectionName, "c-1", "azure", null, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _backend.DeleteAsync(CollectionName, "c-1", cts.Token));
    }

    [Fact]
    public async Task DeleteAsync_RemovesChunk()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        await _backend.IndexAsync(CollectionName, "to-delete",
            "Content about Azure cloud services.", null, ct);

        var before = await _backend.SearchAsync(CollectionName, "Azure", 10, ct);
        Assert.Single(before);

        await _backend.DeleteAsync(CollectionName, "to-delete", ct);

        var after = await _backend.SearchAsync(CollectionName, "Azure", 10, ct);
        Assert.Empty(after);
    }
}
