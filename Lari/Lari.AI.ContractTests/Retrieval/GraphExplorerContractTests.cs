using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract of <see cref="IGraphExplorer"/>: counts, search by name and type, entity detail with neighbors and sources,
/// bounds, and tenant isolation. A store that implements both ports is checked through the same instance.
/// </summary>
public abstract class GraphExplorerContractTests : IAsyncLifetime
{
    private IGraphDocumentStore? _store;
    private IGraphExplorer? _explorer;

    protected abstract Task<(IGraphDocumentStore Store, IGraphExplorer Explorer)?> CreateAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    /// <summary>Contained in every tenant id this instance creates, so a store can clean up after it.</summary>
    protected string RunMarker { get; } = $"x{Guid.NewGuid():N}";

    public async ValueTask InitializeAsync()
    {
        var created = await CreateAsync();
        _store = created?.Store;
        _explorer = created?.Explorer;
    }

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string NewTenant() => $"tenant-{RunMarker}-{Guid.NewGuid():N}";

    private (IGraphDocumentStore Store, IGraphExplorer Explorer) Require()
    {
        if (_store is null || _explorer is null) Assert.Skip("The graph store is not available in this environment.");
        return (_store!, _explorer!);
    }

    private static GraphEntity Entity(string name, string type)
        => new($"e-{name.ToLowerInvariant()}", name, type, name.ToLowerInvariant());

    private static GraphDocument Document(string tenant, string title, params (string Text, GraphEntity[] Entities)[] chunks)
    {
        var id = Guid.NewGuid();
        return new GraphDocument(
            id, tenant, title, "f.txt",
            chunks.Select((c, i) => new GraphChunk($"{id}-{i}", i, c.Text, null, null, c.Entities)).ToArray());
    }

    private static readonly GraphEntity Ada = Entity("Ada", "Person");
    private static readonly GraphEntity Acme = Entity("Acme", "Organization");
    private static readonly GraphEntity Paris = Entity("Paris", "Location");

    private async Task<(IGraphExplorer Explorer, string Tenant)> SeedAsync()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        await store.IndexDocumentAsync(Document(tenant, "Doc A", ("Ada works at Acme in Paris", [Ada, Acme, Paris]), ("Ada again", [Ada])), Ct);
        await store.IndexDocumentAsync(Document(tenant, "Doc B", ("Acme news", [Acme])), Ct);
        return (explorer, tenant);
    }

    [Fact]
    public async Task Summary_CountsEntitiesMentionsDocumentsChunksAndTypes()
    {
        var (explorer, tenant) = await SeedAsync();

        var summary = await explorer.GetSummaryAsync(tenant, Ct);

        Assert.Equal(3, summary.Entities);
        Assert.Equal(5, summary.Relationships);
        Assert.Equal(2, summary.Documents);
        Assert.Equal(3, summary.Chunks);
        Assert.Equal(["Location", "Organization", "Person"], summary.EntityTypes.Select(t => t.Type).Order());
        Assert.All(summary.EntityTypes, t => Assert.Equal(1, t.Count));
    }

    [Fact]
    public async Task Summary_OfAnEmptyTenant_IsZero()
    {
        var (_, explorer) = Require();

        var summary = await explorer.GetSummaryAsync(NewTenant(), Ct);

        Assert.Equal(0, summary.Entities);
        Assert.Equal(0, summary.Relationships);
        Assert.Empty(summary.EntityTypes);
    }

    [Fact]
    public async Task Search_MatchesNameCaseInsensitively_RanksByMentions_AndFiltersByType()
    {
        var (explorer, tenant) = await SeedAsync();

        var all = await explorer.SearchEntitiesAsync(tenant, null, null, 10, 0, Ct);
        Assert.Equal(["Acme", "Ada", "Paris"], all.Select(e => e.Name).Order());
        Assert.Equal(2, all.Single(e => e.Name == "Acme").Mentions);
        Assert.Equal(2, all.Single(e => e.Name == "Ada").Mentions);
        Assert.Equal(1, all.Single(e => e.Name == "Paris").Mentions);
        Assert.Equal("Paris", all[^1].Name);

        var byName = await explorer.SearchEntitiesAsync(tenant, "AC", null, 10, 0, Ct);
        Assert.Equal("Acme", Assert.Single(byName).Name);

        var byType = await explorer.SearchEntitiesAsync(tenant, null, "person", 10, 0, Ct);
        Assert.Equal("Ada", Assert.Single(byType).Name);
    }

    [Fact]
    public async Task Search_ListsOneRowPerEntity_WhenCollectionsIngestInParallel()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var collections = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        var documents = collections
            .SelectMany(collection => Enumerable.Range(0, 3).Select(i =>
                Document(tenant, $"Doc {collection:N}-{i}", ("Ada works at Acme in Paris", [Ada, Acme, Paris])) with { CollectionId = collection }))
            .ToArray();

        await Task.WhenAll(documents.Select(document => store.IndexDocumentAsync(document, Ct)));

        var listing = await explorer.SearchEntitiesAsync(tenant, null, null, 100, 0, Ct);
        Assert.Equal(3, listing.Count);
        Assert.Equal(listing.Count, listing.Select(e => e.Id).Distinct().Count());
        Assert.All(listing, e => Assert.Equal(documents.Length, e.Mentions));
        Assert.Equal(3, (await explorer.GetSummaryAsync(tenant, Ct)).Entities);
    }

    [Fact]
    public async Task Search_AppliesLimitAndOffset()
    {
        var (explorer, tenant) = await SeedAsync();

        var first = await explorer.SearchEntitiesAsync(tenant, null, null, 2, 0, Ct);
        var rest = await explorer.SearchEntitiesAsync(tenant, null, null, 2, 2, Ct);

        Assert.Equal(2, first.Count);
        Assert.Single(rest);
        Assert.DoesNotContain(rest[0].Id, first.Select(e => e.Id));
    }

    [Fact]
    public async Task Search_NeverCrossesTenant()
    {
        var (explorer, _) = await SeedAsync();

        Assert.Empty(await explorer.SearchEntitiesAsync(NewTenant(), "Ada", null, 10, 0, Ct));
    }

    [Fact]
    public async Task Search_TreatsQueryTextAsDataNotAsAQuery()
    {
        var (explorer, tenant) = await SeedAsync();

        Assert.Empty(await explorer.SearchEntitiesAsync(tenant, "') RETURN 1 //", null, 10, 0, Ct));
        Assert.Empty(await explorer.SearchEntitiesAsync(tenant, null, "x' OR 1=1 OR '", 10, 0, Ct));
    }

    [Fact]
    public async Task Detail_ReturnsNeighborsBySharedChunksAndTheSourceChunks()
    {
        var (explorer, tenant) = await SeedAsync();
        var ada = (await explorer.SearchEntitiesAsync(tenant, "Ada", null, 1, 0, Ct)).Single();

        var detail = await explorer.GetEntityAsync(tenant, ada.Id, 10, 10, Ct);

        Assert.NotNull(detail);
        Assert.Equal("Ada", detail!.Entity.Name);
        Assert.Equal(2, detail.Entity.Mentions);
        Assert.Equal(["Acme", "Paris"], detail.Neighbors.Select(n => n.Entity.Name).Order());
        Assert.All(detail.Neighbors, n => Assert.Equal(1, n.SharedChunks));
        Assert.Equal(2, detail.TotalNeighbors);
        Assert.Equal(2, detail.TotalSources);
        Assert.Equal([0, 1], detail.Sources.Select(s => s.ChunkIndex).Order());
        Assert.All(detail.Sources, s => Assert.Equal("Doc A", s.DocumentTitle));
        Assert.DoesNotContain(detail.Neighbors, n => n.Entity.Id == ada.Id);
    }

    [Fact]
    public async Task Detail_CapsNeighborsAndSources_ButReportsTheTotals()
    {
        var (explorer, tenant) = await SeedAsync();
        var acme = (await explorer.SearchEntitiesAsync(tenant, "Acme", null, 1, 0, Ct)).Single();

        var detail = await explorer.GetEntityAsync(tenant, acme.Id, 1, 1, Ct);

        Assert.Single(detail!.Neighbors);
        Assert.Equal(2, detail.TotalNeighbors);
        Assert.Single(detail.Sources);
        Assert.Equal(2, detail.TotalSources);
        // The page limit is not the store's counting cap: the totals here are exact.
        Assert.False(detail.Truncated);
    }

    [Fact]
    public async Task Detail_OfAnotherTenantsEntity_IsNull()
    {
        var (explorer, tenant) = await SeedAsync();
        var ada = (await explorer.SearchEntitiesAsync(tenant, "Ada", null, 1, 0, Ct)).Single();

        Assert.Null(await explorer.GetEntityAsync(NewTenant(), ada.Id, 10, 10, Ct));
        Assert.Null(await explorer.GetEntityAsync(tenant, "no-such-entity", 10, 10, Ct));
    }

    private static GraphDocument InCollection(GraphDocument document, Guid collectionId) => document with { CollectionId = collectionId };

    [Fact]
    public async Task GetCollectionGraph_CountsDocumentsChunksAndEntitiesOfTheCollectionOnly()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        var docA = InCollection(Document(tenant, "Doc A", ("Ada works at Acme in Paris", [Ada, Acme, Paris]), ("Ada again", [Ada])), mine);
        var docB = InCollection(Document(tenant, "Doc B", ("Acme news", [Acme])), mine);
        var elsewhere = InCollection(Document(tenant, "Doc C", ("Paris only", [Paris]), ("nothing here", [])), other);
        await store.IndexDocumentAsync(docA, Ct);
        await store.IndexDocumentAsync(docB, Ct);
        await store.IndexDocumentAsync(elsewhere, Ct);

        var view = await explorer.GetCollectionGraphAsync(tenant, mine, 0, 10, Ct);

        Assert.Equal(2, view.Documents);
        Assert.Equal(3, view.Chunks);
        Assert.Equal(3, view.Entities);
        Assert.Equal(5, view.Relationships);
        Assert.Equal(2, view.DocumentPage.Count);
        var a = view.DocumentPage.Single(d => d.DocumentId == docA.Id);
        Assert.Equal(2, a.ChunkCount);
        Assert.Equal(3, a.EntityCount);
        var b = view.DocumentPage.Single(d => d.DocumentId == docB.Id);
        Assert.Equal(1, b.ChunkCount);
        Assert.Equal(1, b.EntityCount);

        var empty = await explorer.GetCollectionGraphAsync(tenant, Guid.NewGuid(), 0, 10, Ct);
        Assert.Equal(0, empty.Documents);
        Assert.Empty(empty.DocumentPage);
        var foreign = await explorer.GetCollectionGraphAsync(NewTenant(), mine, 0, 10, Ct);
        Assert.Equal(0, foreign.Documents);
    }

    [Fact]
    public async Task GetDocumentCounts_AnswersOnlyTheRequestedDocumentsOfTheCollection()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var mine = Guid.NewGuid();
        var docA = InCollection(Document(tenant, "Doc A", ("Ada works at Acme in Paris", [Ada, Acme, Paris]), ("Ada again", [Ada])), mine);
        var docB = InCollection(Document(tenant, "Doc B", ("Acme news", [Acme])), mine);
        var elsewhere = InCollection(Document(tenant, "Doc C", ("Paris only", [Paris])), Guid.NewGuid());
        await store.IndexDocumentAsync(docA, Ct);
        await store.IndexDocumentAsync(docB, Ct);
        await store.IndexDocumentAsync(elsewhere, Ct);

        var counts = await explorer.GetDocumentCountsAsync(tenant, mine, [docA.Id, elsewhere.Id, Guid.NewGuid()], Ct);

        var a = Assert.Single(counts);
        Assert.Equal(docA.Id, a.DocumentId);
        Assert.Equal(2, a.ChunkCount);
        Assert.Equal(3, a.EntityCount);
        Assert.Empty(await explorer.GetDocumentCountsAsync(tenant, mine, [], Ct));
        Assert.Empty(await explorer.GetDocumentCountsAsync(NewTenant(), mine, [docA.Id], Ct));
    }

    [Fact]
    public async Task GetDocumentGraph_ReturnsEntityCountsPerChunk()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var collection = Guid.NewGuid();
        var doc = InCollection(Document(tenant, "Doc A", ("Ada works at Acme in Paris", [Ada, Acme, Paris]), ("plain text", []), ("Ada again", [Ada])), collection);
        await store.IndexDocumentAsync(doc, Ct);

        var view = await explorer.GetDocumentGraphAsync(tenant, doc.Id, 10, Ct);

        Assert.NotNull(view);
        Assert.Equal(collection, view!.CollectionId);
        Assert.Equal([(0, 3), (1, 0), (2, 1)], view.ChunkEntityCounts.Select(c => (c.ChunkIndex, c.EntityCount)));
        Assert.Equal("Ada", view.TopEntities[0].Name);
        Assert.Equal(2, view.TopEntities[0].Mentions);
        Assert.Equal(3, view.TopEntities.Count);
    }

    [Fact]
    public async Task GetDocumentGraph_OfAnotherTenantIsNull()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var doc = Document(tenant, "Doc A", ("Ada", [Ada]));
        await store.IndexDocumentAsync(doc, Ct);

        Assert.Null(await explorer.GetDocumentGraphAsync(NewTenant(), doc.Id, 10, Ct));
        Assert.Null(await explorer.GetDocumentGraphAsync(tenant, Guid.NewGuid(), 10, Ct));
    }

    [Fact]
    public async Task GetChunk_ReturnsNeighboursAndRelatedChunks()
    {
        var (explorer, tenant) = await SeedAsync();
        var ada = (await explorer.SearchEntitiesAsync(tenant, "Ada", null, 1, 0, Ct)).Single();
        var source = (await explorer.GetEntityAsync(tenant, ada.Id, 10, 10, Ct))!.Sources.Single(s => s.ChunkIndex == 0);

        var view = await explorer.GetChunkAsync(tenant, source.ChunkId, 10, Ct);

        Assert.NotNull(view);
        Assert.Equal(source.ChunkId, view!.ChunkId);
        Assert.Equal(0, view.ChunkIndex);
        Assert.Equal("Ada works at Acme in Paris", view.Content);
        Assert.Equal(["Acme", "Ada", "Paris"], view.Entities.Select(e => e.Name).Order());
        Assert.Equal(2, view.Related.Count);
        Assert.Equal(1, view.Related.Single(r => r.Excerpt == "Ada again").SharedEntities);
        Assert.Equal(1, view.Related.Single(r => r.Excerpt == "Acme news").SharedEntities);
        Assert.NotNull(view.DocumentId);
        Assert.Null(await explorer.GetChunkAsync(NewTenant(), source.ChunkId, 10, Ct));
        Assert.Null(await explorer.GetChunkAsync(tenant, "no-such-chunk", 10, Ct));
    }

    [Fact]
    public async Task Limits_AreRespected()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var collection = Guid.NewGuid();
        var docs = Enumerable.Range(0, 3)
            .Select(i => InCollection(Document(tenant, $"Doc {i}", ("Ada works at Acme in Paris", [Ada, Acme, Paris])), collection))
            .ToList();
        foreach (var doc in docs) await store.IndexDocumentAsync(doc, Ct);

        var page = await explorer.GetCollectionGraphAsync(tenant, collection, 1, 1, Ct);
        Assert.Equal(3, page.Documents);
        Assert.Single(page.DocumentPage);
        Assert.Equal(docs.Select(d => d.Id.ToString()).Order(StringComparer.Ordinal).ElementAt(1), page.DocumentPage[0].DocumentId.ToString());

        var documentView = await explorer.GetDocumentGraphAsync(tenant, docs[0].Id, 2, Ct);
        Assert.Equal(2, documentView!.TopEntities.Count);

        var chunk = await explorer.GetChunkAsync(tenant, $"{docs[0].Id}-0", 1, Ct);
        Assert.Single(chunk!.Related);
    }

    [Fact]
    public async Task EntitiesDisappearWithTheirLastDocument()
    {
        var (store, explorer) = Require();
        var tenant = NewTenant();
        var doc = Document(tenant, "Only", ("Ada here", [Ada]));
        await store.IndexDocumentAsync(doc, Ct);
        Assert.Equal(1, (await explorer.GetSummaryAsync(tenant, Ct)).Entities);

        await store.DeleteDocumentAsync(tenant, doc.Id, Ct);

        Assert.Equal(0, (await explorer.GetSummaryAsync(tenant, Ct)).Entities);
    }
}
