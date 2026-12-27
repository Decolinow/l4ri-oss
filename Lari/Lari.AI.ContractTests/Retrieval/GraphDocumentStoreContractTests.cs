using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract every <see cref="IGraphDocumentStore"/> must satisfy: tenant and collection isolation, replacement
/// of a re-indexed document, delete cascade, chunk entities, and chunk ids that keep the identity rule
/// <c>{documentId}-{chunkIndex}</c> they were indexed with.
/// </summary>
public abstract class GraphDocumentStoreContractTests : IAsyncLifetime
{
    private IGraphDocumentStore? _store;

    protected abstract Task<IGraphDocumentStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    /// <summary>Contained in every tenant id this test instance creates, so a store can clean up after it.</summary>
    protected string RunMarker { get; } = $"c{Guid.NewGuid():N}";

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task Index_ThenSearch_FindsTheChunk()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Document(tenant, "zephyr quartz marmot", "lantern");
        await store.IndexDocumentAsync(document, Ct);

        var results = await store.SearchAsync(tenant, "zephyr", 10, null, Ct);

        var hit = Assert.Single(results);
        Assert.Equal(document.Chunks[0].Id, hit.Id);
        Assert.Equal(0, hit.ChunkIndex);
        Assert.Equal("zephyr quartz marmot", hit.Content);
    }

    [Fact]
    public async Task Search_NeverCrossesTenant()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        await store.IndexDocumentAsync(Document(tenant, "zephyr quartz"), Ct);

        Assert.Empty(await store.SearchAsync(NewTenant(), "zephyr", 10, null, Ct));
    }

    [Fact]
    public async Task Search_NeverCrossesCollection()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var collectionA = Guid.NewGuid();
        var collectionB = Guid.NewGuid();
        var inA = Document(tenant, "zephyr alpha") with { CollectionId = collectionA };
        var inB = Document(tenant, "zephyr beta") with { CollectionId = collectionB };
        await store.IndexDocumentAsync(inA, Ct);
        await store.IndexDocumentAsync(inB, Ct);

        var results = await store.SearchAsync(tenant, "zephyr", 10, collectionA, Ct);

        Assert.Equal([inA.Chunks[0].Id], results.Select(r => r.Id));
        Assert.Equal(2, (await store.SearchAsync(tenant, "zephyr", 10, null, Ct)).Count);
    }

    [Fact]
    public async Task Index_SameDocumentTwice_ReplacesItsChunks()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var first = Document(tenant, "zephyr alpha", "zephyr beta");
        await store.IndexDocumentAsync(first, Ct);
        var second = first with { Chunks = [Chunk(first.Id, 0, "quartz gamma")] };

        await store.IndexDocumentAsync(second, Ct);

        Assert.Empty(await store.SearchAsync(tenant, "zephyr", 10, null, Ct));
        var hit = Assert.Single(await store.SearchAsync(tenant, "quartz", 10, null, Ct));
        Assert.Equal(first.Chunks[0].Id, hit.Id);
    }

    [Fact]
    public async Task Index_SameDocumentTwice_DropsTheEntitiesTheNewTextNoLongerMentions()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        var acme = new GraphEntity("entity-acme", "Acme", "organization", "acme");
        var globex = new GraphEntity("entity-globex", "Globex", "organization", "globex");
        var first = new GraphDocument(id, tenant, "Title", "file.txt", [Chunk(id, 0, "zephyr alpha", [acme])]);
        await store.IndexDocumentAsync(first, Ct);

        await store.IndexDocumentAsync(first with { Chunks = [Chunk(id, 0, "quartz gamma", [globex])] }, Ct);

        Assert.Equal(["Globex"], (await store.GetChunkEntitiesAsync(tenant, $"{id}-0", Ct)).Select(entity => entity.Name));
    }

    [Fact]
    public async Task Index_SameDocumentIdForAnotherTenant_DoesNotTakeOverTheChunks()
    {
        var store = RequireStore();
        var owner = NewTenant();
        var intruder = NewTenant();
        var original = Document(owner, "zephyr owner");
        await store.IndexDocumentAsync(original, Ct);

        await store.IndexDocumentAsync(original with { TenantId = intruder, Chunks = [Chunk(original.Id, 0, "quartz intruder")] }, Ct);

        var kept = Assert.Single(await store.SearchAsync(owner, "zephyr", 10, null, Ct));
        Assert.Equal("zephyr owner", kept.Content);
        Assert.Empty(await store.SearchAsync(owner, "quartz", 10, null, Ct));
        Assert.Equal("quartz intruder", Assert.Single(await store.SearchAsync(intruder, "quartz", 10, null, Ct)).Content);
    }

    [Fact]
    public async Task Delete_RemovesDocumentAndChunks()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        var entity = new GraphEntity("entity-acme", "Acme", "organization", "acme");
        var document = new GraphDocument(
            id, tenant, "Title", "file.txt", [Chunk(id, 0, "zephyr alpha", [entity]), Chunk(id, 1, "zephyr beta")]);
        await store.IndexDocumentAsync(document, Ct);

        await store.DeleteDocumentAsync(tenant, document.Id, Ct);

        Assert.Empty(await store.SearchAsync(tenant, "zephyr", 10, null, Ct));
        Assert.Empty(await store.GetChunkEntitiesAsync(tenant, document.Chunks[0].Id, Ct));
    }

    [Fact]
    public async Task Delete_WithAnotherTenant_RemovesNothing()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Document(tenant, "zephyr alpha");
        await store.IndexDocumentAsync(document, Ct);

        await store.DeleteDocumentAsync(NewTenant(), document.Id, Ct);

        Assert.Single(await store.SearchAsync(tenant, "zephyr", 10, null, Ct));
    }

    [Fact]
    public async Task Delete_UnknownDocument_DoesNotThrow()
    {
        var store = RequireStore();

        await store.DeleteDocumentAsync(NewTenant(), Guid.NewGuid(), Ct);
    }

    [Fact]
    public async Task GetChunkEntities_ReturnsTheEntitiesOfThatChunkOnly()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        var acme = new GraphEntity("entity-acme", "Acme", "organization", "acme");
        var berlin = new GraphEntity("entity-berlin", "Berlin", "place", "berlin");
        var document = new GraphDocument(
            id, tenant, "Title", "file.txt", [Chunk(id, 0, "zephyr acme", [acme]), Chunk(id, 1, "quartz berlin", [berlin])]);
        await store.IndexDocumentAsync(document, Ct);

        var first = await store.GetChunkEntitiesAsync(tenant, document.Chunks[0].Id, Ct);
        var second = await store.GetChunkEntitiesAsync(tenant, document.Chunks[1].Id, Ct);

        Assert.Equal(["entity-acme"], first.Select(e => e.Id));
        Assert.Equal("Acme", first[0].Name);
        Assert.Equal("organization", first[0].Type);
        Assert.Equal("acme", first[0].NormalizedName);
        Assert.Equal(["entity-berlin"], second.Select(e => e.Id));
    }

    [Fact]
    public async Task GetChunkEntities_UnknownChunk_ReturnsEmpty()
    {
        var store = RequireStore();

        Assert.Empty(await store.GetChunkEntitiesAsync(NewTenant(), $"{Guid.NewGuid()}-0", Ct));
    }

    [Fact]
    public async Task GetChunkEntities_WithAnotherTenant_ReturnsEmpty()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var id = Guid.NewGuid();
        var document = new GraphDocument(
            id, tenant, "Title", "file.txt", [Chunk(id, 0, "zephyr acme", [new GraphEntity("entity-acme", "Acme", "organization", "acme")])]);
        await store.IndexDocumentAsync(document, Ct);

        Assert.Empty(await store.GetChunkEntitiesAsync(NewTenant(), document.Chunks[0].Id, Ct));
    }

    [Fact]
    public async Task Search_LimitIsRespected()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        await store.IndexDocumentAsync(Document(tenant, "zephyr one", "zephyr two", "zephyr three", "zephyr four"), Ct);

        Assert.Equal(2, (await store.SearchAsync(tenant, "zephyr", 2, null, Ct)).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Search_BlankQuery_ReturnsEmpty(string query)
    {
        var store = RequireStore();
        var tenant = NewTenant();
        await store.IndexDocumentAsync(Document(tenant, "zephyr quartz"), Ct);

        Assert.Empty(await store.SearchAsync(tenant, query, 10, null, Ct));
    }

    [Fact]
    public async Task ChunkIds_AreDocumentIdDashIndex()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var document = Document(tenant, "zephyr one", "zephyr two", "zephyr three");
        await store.IndexDocumentAsync(document, Ct);

        var results = await store.SearchAsync(tenant, "zephyr", 10, null, Ct);

        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.Equal($"{document.Id}-{r.ChunkIndex}", r.Id));
        Assert.Equal([0, 1, 2], results.Select(r => r.ChunkIndex).Order());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewTenant() => $"tenant-{RunMarker}-{Guid.NewGuid():N}";

    private static GraphChunk Chunk(Guid documentId, int index, string content, IReadOnlyList<GraphEntity>? entities = null)
        => new($"{documentId}-{index}", index, content, null, null, entities);

    private static GraphDocument Document(string tenant, params string[] chunks)
    {
        var id = Guid.NewGuid();
        return new GraphDocument(id, tenant, "Title", "file.txt", chunks.Select((content, index) => Chunk(id, index, content)).ToArray());
    }

    private IGraphDocumentStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The graph document store is not available in this environment.");
        }

        return _store;
    }
}
