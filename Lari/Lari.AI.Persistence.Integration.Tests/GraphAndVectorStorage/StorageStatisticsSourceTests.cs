using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Graph.Neo4j.Storage;
using Lari.AI.VectorStorage.Qdrant.Status;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Neo4j.Driver;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The Qdrant card against a real Qdrant: two collections with 5 and 7 points show their points and dimensions.</summary>
public sealed class QdrantStorageStatisticsSourceTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private QdrantClient? _client;
    private readonly List<string> _created = [];

    public async ValueTask InitializeAsync() => _client = await IntegrationInfrastructure.TryConnectQdrantAsync();

    public async ValueTask DisposeAsync()
    {
        if (_client is null) return;
        foreach (var name in _created)
        {
            try { await _client.DeleteCollectionAsync(name); } catch { /* best-effort cleanup */ }
        }
    }

    private async Task<string> CreateAsync(QdrantVectorStore store, int dimensions, int points)
    {
        var name = $"stats-{Guid.NewGuid():N}";
        _created.Add(name);
        await store.CreateCollectionAsync(name, dimensions, VectorDistance.Cosine, Ct);
        await store.UpsertAsync(
            name,
            Enumerable.Range(0, points).Select(i => new VectorRecord($"p-{i}", Enumerable.Repeat(0.5f, dimensions).ToArray())),
            Ct);
        return name;
    }

    [Fact]
    public async Task TwoCollectionsShowTheirPointsAndDimensions()
    {
        if (_client is null) Assert.Skip("Qdrant is not reachable.");
        var store = new QdrantVectorStore(_client);
        var five = await CreateAsync(store, 4, 5);
        var seven = await CreateAsync(store, 8, 7);

        var card = await new QdrantStorageStatisticsSource(_client).CollectAsync(
            new StorageStatisticsContext("default", true, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: false), Ct);

        var rows = card.Tables.Single().Rows;
        var first = rows.Single(row => (string)row["collection"]! == five);
        var second = rows.Single(row => (string)row["collection"]! == seven);
        Assert.Equal(5L, first["points"]);
        Assert.Equal(4, first["dimensions"]);
        Assert.Equal(7L, second["points"]);
        Assert.Equal(8, second["dimensions"]);
    }
}

/// <summary>The Neo4j card against a real Neo4j: the tenant counts equal the explorer summary, the install-wide counts cover every tenant.</summary>
public sealed class Neo4jStorageStatisticsSourceTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedResolver(IGraphStoreHandle handle) : IGraphStoreResolver
    {
        public ValueTask<IGraphStoreHandle> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(handle);
    }

    private sealed class FixedHandle(IGraphDocumentStore store) : IGraphStoreHandle
    {
        public IGraphDocumentStore DocumentStore { get; } = store;

        public IGraphRetrievalBackend RetrievalBackend => throw new NotSupportedException();
    }

    private IDriver? _driver;
    private readonly string _marker = $"x{Guid.NewGuid():N}";

    public async ValueTask InitializeAsync() => _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();

    public async ValueTask DisposeAsync()
    {
        if (_driver is null) return;
        await using (var session = _driver.AsyncSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync("MATCH (n) WHERE n.tenantId CONTAINS $marker DETACH DELETE n", new { marker = _marker });
                return true;
            });
        }

        await _driver.DisposeAsync();
    }

    private static GraphDocument Document(string tenant, string title)
    {
        var id = Guid.NewGuid();
        var entity = new GraphEntity($"e-{title}", title, "Organization", title.ToLowerInvariant());
        return new GraphDocument(id, tenant, title, "f.txt", [new GraphChunk($"{id}-0", 0, "text", null, null, [entity])]);
    }

    [Fact]
    public async Task TheTenantCountsEqualTheExplorerSummaryAndTheInstallWideCountsCoverTheTenants()
    {
        if (_driver is null) Assert.Skip("Neo4j is not reachable.");
        var store = new Neo4jGraphDocumentStore(_driver);
        var tenantA = $"tenant-{_marker}-a";
        var tenantB = $"tenant-{_marker}-b";
        await store.IndexDocumentAsync(Document(tenantA, "acme"), Ct);
        await store.IndexDocumentAsync(Document(tenantB, "globex"), Ct);
        var source = new Neo4jStorageStatisticsSource(_driver, new FixedResolver(new FixedHandle(store)));

        var tenantCard = await source.CollectAsync(new StorageStatisticsContext(tenantA, false, DateTimeOffset.UtcNow, new StatusThresholds()), Ct);
        var hostCard = await source.CollectAsync(new StorageStatisticsContext(tenantA, true, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: false), Ct);

        var summary = await store.GetSummaryAsync(tenantA, Ct);
        Assert.Equal(summary.Entities, (int)tenantCard.Totals.Single(metric => metric.Key == "entities").Value);
        Assert.Equal(summary.Chunks, (int)tenantCard.Totals.Single(metric => metric.Key == "chunks").Value);
        Assert.DoesNotContain(tenantCard.Totals, metric => metric.Scope == StatusScope.Host);
        var nodes = hostCard.Totals.Single(metric => metric.Key == "nodes").Value;
        var summaryB = await store.GetSummaryAsync(tenantB, Ct);
        Assert.True(nodes >= summary.Entities + summary.Chunks + summary.Documents + summaryB.Entities + summaryB.Chunks + summaryB.Documents);
        Assert.DoesNotContain(hostCard.Totals, metric => metric.Scope == StatusScope.Tenant);
    }
}
