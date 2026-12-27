using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract every <see cref="IKeywordRetrievalBackend"/> must satisfy: collection scoping, positive scores
/// (the port does not promise the range [0, 1]: BM25 is unbounded), the document and chunk metadata that fusion needs,
/// the document filter, hostile query text and replace-by-chunk-id.
/// </summary>
public abstract class KeywordRetrievalBackendContractTests : IAsyncLifetime
{
    private readonly List<string> _collections = [];
    private IKeywordRetrievalBackend? _backend;

    protected abstract Task<IKeywordRetrievalBackend?> CreateBackendAsync();

    /// <summary>Whether the backend keeps its index across a restart and shares it between replicas.</summary>
    protected abstract bool ExpectedDurable { get; }

    /// <summary>Removes what the test indexed into <paramref name="collectionNames"/>.</summary>
    protected virtual ValueTask DisposeBackendAsync(IReadOnlyList<string> collectionNames) => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _backend = await CreateBackendAsync();

    public ValueTask DisposeAsync() => DisposeBackendAsync(_collections);

    [Fact]
    public void IsDurable_MatchesTheBackend()
    {
        var (backend, _) = NewCollection();

        Assert.Equal(ExpectedDurable, backend.IsDurable);
    }

    [Fact]
    public async Task Index_ThenSearch_Finds()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr quartz marmot", null, Ct);

        var results = await backend.SearchAsync(collection, "zephyr", 5, Ct);

        var hit = Assert.Single(results);
        Assert.Equal("c1", hit.Id);
        Assert.Equal("zephyr quartz marmot", hit.Content);
        Assert.Equal("keyword", hit.Strategy);
    }

    [Fact]
    public async Task DeleteByDocument_RemovesOnlyThatDocumentsEntries_InThatCollection()
    {
        var (backend, collection) = NewCollection();
        var other = NewName();
        _collections.Add(other);
        var doc1 = new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "doc-1" };
        var doc2 = new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "doc-2" };
        await backend.IndexAsync(collection, "a1", "zephyr quartz", doc1, Ct);
        await backend.IndexAsync(collection, "a2", "zephyr marmot", doc1, Ct);
        await backend.IndexAsync(collection, "b1", "zephyr lantern", doc2, Ct);
        await backend.IndexAsync(other, "x1", "zephyr elsewhere", doc1, Ct);

        await backend.DeleteByDocumentAsync(collection, "doc-1", Ct);
        await backend.DeleteByDocumentAsync(collection, "doc-unknown", Ct);

        Assert.Equal("b1", Assert.Single(await backend.SearchAsync(collection, "zephyr", 10, Ct)).Id);
        Assert.Equal("x1", Assert.Single(await backend.SearchAsync(other, "zephyr", 10, Ct)).Id);
    }

    [Fact]
    public async Task DeleteCollection_RemovesEveryEntryOfTheCollectionOnly()
    {
        var (backend, collection) = NewCollection();
        var other = NewName();
        _collections.Add(other);
        await backend.IndexAsync(collection, "a1", "zephyr quartz", null, Ct);
        await backend.IndexAsync(collection, "a2", "zephyr marmot", null, Ct);
        await backend.IndexAsync(other, "x1", "zephyr elsewhere", null, Ct);

        await backend.DeleteCollectionAsync(collection, Ct);
        await backend.DeleteCollectionAsync(collection, Ct);

        Assert.Empty(await backend.SearchAsync(collection, "zephyr", 10, Ct));
        Assert.Equal("x1", Assert.Single(await backend.SearchAsync(other, "zephyr", 10, Ct)).Id);
    }

    [Fact]
    public async Task Search_IsScopedToTheCollection()
    {
        var (backend, collection) = NewCollection();
        var other = NewName();
        _collections.Add(other);
        await backend.IndexAsync(collection, "c1", "zephyr quartz", null, Ct);
        await backend.IndexAsync(other, "c2", "zephyr lantern", null, Ct);

        var results = await backend.SearchAsync(collection, "zephyr", 5, Ct);

        Assert.Equal(["c1"], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Search_UnknownCollection_ReturnsEmpty()
    {
        var (backend, _) = NewCollection();

        Assert.Empty(await backend.SearchAsync(NewName(), "zephyr", 5, Ct));
    }

    [Fact]
    public async Task Search_LimitIsRespected()
    {
        var (backend, collection) = NewCollection();
        for (var i = 0; i < 5; i++)
        {
            await backend.IndexAsync(collection, $"c{i}", $"zephyr entry{i}", null, Ct);
        }

        Assert.Equal(2, (await backend.SearchAsync(collection, "zephyr", 2, Ct)).Count);
    }

    [Fact]
    public async Task Search_ResultsAreOrderedByScoreDescending()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "one", "zephyr", null, Ct);
        await backend.IndexAsync(collection, "two", "zephyr quartz", null, Ct);
        await backend.IndexAsync(collection, "three", "zephyr quartz marmot", null, Ct);
        await backend.IndexAsync(collection, "none", "lantern", null, Ct);

        var results = await backend.SearchAsync(collection, "zephyr quartz marmot", 10, Ct);

        Assert.Equal(3, results.Count);
        Assert.Equal(results.OrderByDescending(r => r.Score).Select(r => r.Id), results.Select(r => r.Id));
        Assert.Equal("three", results[0].Id);
    }

    [Fact]
    public async Task Search_ScoresArePositive()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr quartz", null, Ct);
        await backend.IndexAsync(collection, "c2", "zephyr", null, Ct);

        var results = await backend.SearchAsync(collection, "zephyr quartz", 10, Ct);

        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.True(r.Score > 0));
    }

    [Fact]
    public async Task Search_ResultCarriesDocumentIdAndChunkIndexMetadata()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(
            collection,
            "doc-1-3",
            "zephyr quartz",
            new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "doc-1", [RagMetadataKeys.ChunkIndex] = 3 },
            Ct);

        var hit = Assert.Single(await backend.SearchAsync(collection, "zephyr", 5, Ct));

        Assert.NotNull(hit.Metadata);
        Assert.Equal("doc-1", hit.Metadata[RagMetadataKeys.DocumentId]?.ToString());
        Assert.Equal(3, Convert.ToInt32(hit.Metadata[RagMetadataKeys.ChunkIndex]));
    }

    [Fact]
    public async Task Search_WithDocumentFilter_ReturnsOnlyThatDocument()
    {
        var (backend, collection) = NewCollection();
        for (var i = 0; i < 3; i++)
        {
            await backend.IndexAsync(
                collection,
                $"a-{i}",
                "zephyr quartz marmot lantern",
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "doc-a", [RagMetadataKeys.ChunkIndex] = i },
                Ct);
        }

        await backend.IndexAsync(
            collection,
            "b-0",
            "zephyr",
            new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "doc-b", [RagMetadataKeys.ChunkIndex] = 0 },
            Ct);

        // The top-1 overall belongs to doc-a; the filter must apply before the limit.
        var results = await backend.SearchAsync(collection, "zephyr", 1, "doc-b", Ct);

        Assert.Equal(["b-0"], results.Select(r => r.Id));
    }

    [Theory]
    [InlineData("a' OR 1=1 --")]
    [InlineData("(unbalanced")]
    [InlineData("x:y AND")]
    [InlineData("zephyr AND NOT quartz OR")]
    public async Task Search_HostileQuery_DoesNotThrow(string query)
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr quartz", null, Ct);

        var results = await backend.SearchAsync(collection, query, 5, Ct);

        Assert.NotNull(results);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Search_BlankQuery_ReturnsEmpty(string query)
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr quartz", null, Ct);

        Assert.Empty(await backend.SearchAsync(collection, query, 5, Ct));
    }

    [Fact]
    public async Task Index_SameChunkIdTwice_KeepsOne()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr first", null, Ct);
        await backend.IndexAsync(collection, "c1", "zephyr second", null, Ct);

        var results = await backend.SearchAsync(collection, "zephyr", 5, Ct);

        var hit = Assert.Single(results);
        Assert.Equal("zephyr second", hit.Content);
    }

    [Fact]
    public async Task Delete_RemovesTheChunk()
    {
        var (backend, collection) = NewCollection();
        await backend.IndexAsync(collection, "c1", "zephyr quartz", null, Ct);
        await backend.IndexAsync(collection, "c2", "zephyr marmot", null, Ct);

        await backend.DeleteAsync(collection, "c1", Ct);

        var results = await backend.SearchAsync(collection, "zephyr", 5, Ct);
        Assert.Equal(["c2"], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Delete_UnknownChunk_DoesNotThrow()
    {
        var (backend, collection) = NewCollection();

        await backend.DeleteAsync(collection, "missing", Ct);
        await backend.DeleteAsync(NewName(), "missing", Ct);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewName() => $"ct-{Guid.NewGuid():N}";

    private (IKeywordRetrievalBackend Backend, string Collection) NewCollection()
    {
        if (_backend is null)
        {
            Assert.Skip("The keyword backend is not available in this environment.");
        }

        var name = NewName();
        _collections.Add(name);
        return (_backend, name);
    }
}
