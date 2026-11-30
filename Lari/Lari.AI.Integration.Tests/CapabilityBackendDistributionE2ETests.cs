using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.DependencyInjection;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Neo4j.Driver;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.Integration.Tests;

/// <summary>
/// Phase 6 exit-criteria scenario (the distribution contract §7):
/// two tenants, each with RAG ("retrieval") and Memory ("memory") bound to different
/// <c>VectorStorage</c>/<c>GraphStorage</c> module combinations, resolve correctly end to end
/// against real Qdrant + Neo4j containers. The host wires two named Qdrant clusters
/// ("qdrant-rag"/"qdrant-memory") and two named Neo4j clusters ("neo4j-rag"/"neo4j-memory");
/// tenant B's bindings are deliberately crossed so the two tenants end up on opposite
/// cluster combinations. Verification: the active-store providers return the bound module per
/// (tenant, capability), the resolvers hand back distinct store/handle instances per capability,
/// and real vector upsert/search + graph indexing land in the tenant's own namespaces.
/// Skips when either container isn't reachable (same pattern as the other real-infra suites).
/// </summary>
public sealed class CapabilityBackendDistributionE2ETests : IAsyncLifetime
{
    private const string CapabilityRetrieval = "retrieval";
    private const string CapabilityMemory = "memory";

    private readonly string _tenantA = IntegrationInfrastructure.UniqueDatabaseName("capstone_a");
    private readonly string _tenantB = IntegrationInfrastructure.UniqueDatabaseName("capstone_b");
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..12];

    private QdrantClient? _qdrantClient;
    private IDriver? _cleanupDriver;
    private readonly List<string> _createdCollections = [];
    private readonly List<Neo4jGraphStoreHandle> _handles = [];

    public async ValueTask InitializeAsync()
    {
        _qdrantClient = await IntegrationInfrastructure.TryConnectQdrantAsync();
        _cleanupDriver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var handle in _handles)
        {
            await handle.DisposeAsync();
        }

        if (_qdrantClient is not null)
        {
            foreach (var collectionName in _createdCollections)
            {
                try
                {
                    await _qdrantClient.DeleteCollectionAsync(collectionName);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }

        if (_cleanupDriver is not null)
        {
            await using var session = _cleanupDriver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (d:Document) WHERE d.tenantId IN [$tenantA, $tenantB] DETACH DELETE d",
                    new { tenantA = _tenantA, tenantB = _tenantB });
                return true;
            });
            await _cleanupDriver.DisposeAsync();
        }
    }

    [Fact]
    public async Task TwoTenantsWithCrossedCapabilityBindings_ResolveDistinctClustersEndToEnd()
    {
        if (_qdrantClient is null || _cleanupDriver is null)
        {
            Assert.Skip($"Qdrant at {IntegrationInfrastructure.QdrantEndpointForDiagnostics} and Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} are not both reachable.");
        }

        using var provider = BuildProvider();

        var moduleRegistry = new InMemoryModuleRegistry(provider.GetServices<ModuleDescriptor>());
        var enablementStore = BuildEnablementStore();
        var bindingStore = BuildBindingStore();

        var activeVectorProvider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablementStore, bindingStore: bindingStore);
        var activeGraphProvider = new DefaultActiveGraphStoreProvider(moduleRegistry, enablementStore, bindingStore: bindingStore);

        var vectorResolver = new TenantAwareVectorStoreResolver(
            defaultStore: new UnreachableVectorStore(),
            activeVectorStoreProvider: activeVectorProvider,
            factories: provider.GetServices<IVectorStoreFactory>(),
            moduleRegistry: moduleRegistry);

        var graphConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Modules:neo4j-rag:Uri"] = IntegrationInfrastructure.Neo4jUri,
                ["Modules:neo4j-rag:User"] = "neo4j",
                ["Modules:neo4j-rag:Password"] = IntegrationInfrastructure.Neo4jPassword,
                ["Modules:neo4j-memory:Uri"] = IntegrationInfrastructure.Neo4jUri,
                ["Modules:neo4j-memory:User"] = "neo4j",
                ["Modules:neo4j-memory:Password"] = IntegrationInfrastructure.Neo4jPassword
            })
            .Build();

        var graphResolver = new TenantAwareGraphStoreResolver(
            defaultStore: CreateInMemoryDefault(),
            activeGraphStoreProvider: activeGraphProvider,
            factories: provider.GetServices<IGraphStoreFactory>(),
            moduleRegistry: moduleRegistry,
            configuration: graphConfiguration);

        // 1. Provider precedence: every (tenant, capability) resolves to its bound module.
        Assert.Equal("qdrant-rag", await activeVectorProvider.GetActiveVectorStoreAsync(_tenantA, CapabilityRetrieval, TestContext.Current.CancellationToken));
        Assert.Equal("qdrant-memory", await activeVectorProvider.GetActiveVectorStoreAsync(_tenantA, CapabilityMemory, TestContext.Current.CancellationToken));
        Assert.Equal("qdrant-memory", await activeVectorProvider.GetActiveVectorStoreAsync(_tenantB, CapabilityRetrieval, TestContext.Current.CancellationToken));
        Assert.Equal("qdrant-rag", await activeVectorProvider.GetActiveVectorStoreAsync(_tenantB, CapabilityMemory, TestContext.Current.CancellationToken));

        Assert.Equal("neo4j-rag", await activeGraphProvider.GetActiveGraphStoreAsync(_tenantA, CapabilityRetrieval, TestContext.Current.CancellationToken));
        Assert.Equal("neo4j-memory", await activeGraphProvider.GetActiveGraphStoreAsync(_tenantA, CapabilityMemory, TestContext.Current.CancellationToken));
        Assert.Equal("neo4j-memory", await activeGraphProvider.GetActiveGraphStoreAsync(_tenantB, CapabilityRetrieval, TestContext.Current.CancellationToken));
        Assert.Equal("neo4j-rag", await activeGraphProvider.GetActiveGraphStoreAsync(_tenantB, CapabilityMemory, TestContext.Current.CancellationToken));

        // 2. Vector: retrieval and memory are distinct store instances, and the crossed
        //    tenant B lands on the other cluster combination (different instance per
        //    (tenant, capability, module) cache key).
        var tenantARetrieval = Assert.IsType<QdrantVectorStore>(
            await vectorResolver.ResolveAsync(_tenantA, CapabilityRetrieval, TestContext.Current.CancellationToken));
        var tenantAMemory = Assert.IsType<QdrantVectorStore>(
            await vectorResolver.ResolveAsync(_tenantA, CapabilityMemory, TestContext.Current.CancellationToken));
        var tenantBRetrieval = Assert.IsType<QdrantVectorStore>(
            await vectorResolver.ResolveAsync(_tenantB, CapabilityRetrieval, TestContext.Current.CancellationToken));

        Assert.NotSame(tenantARetrieval, tenantAMemory);
        Assert.NotSame(tenantARetrieval, tenantBRetrieval);

        // 3. Graph: same story on the Neo4j side.
        var tenantAGraphRetrieval = Assert.IsType<Neo4jGraphStoreHandle>(
            await graphResolver.ResolveAsync(_tenantA, CapabilityRetrieval, TestContext.Current.CancellationToken));
        var tenantAGraphMemory = Assert.IsType<Neo4jGraphStoreHandle>(
            await graphResolver.ResolveAsync(_tenantA, CapabilityMemory, TestContext.Current.CancellationToken));
        var tenantBGraphRetrieval = Assert.IsType<Neo4jGraphStoreHandle>(
            await graphResolver.ResolveAsync(_tenantB, CapabilityRetrieval, TestContext.Current.CancellationToken));

        Assert.NotSame(tenantAGraphRetrieval, tenantAGraphMemory);
        Assert.NotSame(tenantAGraphRetrieval, tenantBGraphRetrieval);
        _handles.AddRange([tenantAGraphRetrieval, tenantAGraphMemory, tenantBGraphRetrieval]);

        // 4. Real vector round-trip: RAG search hits the tenant-A retrieval namespace,
        //    Memory ranking its own — each collection only ever returns its own doc.
        var ragCollection = $"rag_{_suffix}";
        var memoryCollection = $"mem_{_suffix}";
        _createdCollections.Add(ragCollection);
        _createdCollections.Add(memoryCollection);

        var ragId = Guid.CreateVersion7().ToString();
        var memoryId = Guid.CreateVersion7().ToString();
        await tenantARetrieval.CreateCollectionAsync(ragCollection, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        await tenantAMemory.CreateCollectionAsync(memoryCollection, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        await tenantARetrieval.UpsertAsync(
            ragCollection,
            [new VectorRecord(ragId, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["tenant"] = _tenantA, ["capability"] = CapabilityRetrieval })],
            TestContext.Current.CancellationToken);
        await tenantAMemory.UpsertAsync(
            memoryCollection,
            [new VectorRecord(memoryId, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["tenant"] = _tenantA, ["capability"] = CapabilityMemory })],
            TestContext.Current.CancellationToken);

        var ragHit = Assert.Single(
            await tenantARetrieval.SearchAsync(ragCollection, new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10), TestContext.Current.CancellationToken));
        Assert.Equal(ragId, ragHit.Id);
        var memoryHit = Assert.Single(
            await tenantAMemory.SearchAsync(memoryCollection, new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10), TestContext.Current.CancellationToken));
        Assert.Equal(memoryId, memoryHit.Id);

        // 5. Real graph round-trip: each tenant's RAG handle indexes into its own namespace
        //    (tenant B resolves through the crossed neo4j-memory module).
        await tenantAGraphRetrieval.DocumentStore.IndexDocumentAsync(
            CreateDocument(_tenantA, "rag-a.md"), cancellationToken: TestContext.Current.CancellationToken);
        await tenantBGraphRetrieval.DocumentStore.IndexDocumentAsync(
            CreateDocument(_tenantB, "rag-b.md"), cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _cleanupDriver.AsyncSession();
        var documents = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document)
                WHERE d.tenantId IN [$tenantA, $tenantB]
                RETURN d.tenantId AS tenantId, count(DISTINCT d) AS documents
                """,
                new { tenantA = _tenantA, tenantB = _tenantB });
            return await cursor.ToListAsync();
        });

        Assert.Equal(2, documents.Count);
        Assert.Contains(documents, row => row["tenantId"].As<string>() == _tenantA && row["documents"].As<int>() == 1);
        Assert.Contains(documents, row => row["tenantId"].As<string>() == _tenantB && row["documents"].As<int>() == 1);
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLariQdrantVectorStore(
            host: IntegrationInfrastructure.QdrantHost,
            port: IntegrationInfrastructure.QdrantPort,
            name: "qdrant-rag");
        services.AddLariQdrantVectorStore(
            host: IntegrationInfrastructure.QdrantHost,
            port: IntegrationInfrastructure.QdrantPort,
            name: "qdrant-memory");
        services.AddLariNeo4jMemory(
            uri: IntegrationInfrastructure.Neo4jUri,
            user: "neo4j",
            password: IntegrationInfrastructure.Neo4jPassword,
            name: "neo4j-rag");
        services.AddLariNeo4jMemory(
            uri: IntegrationInfrastructure.Neo4jUri,
            user: "neo4j",
            password: IntegrationInfrastructure.Neo4jPassword,
            name: "neo4j-memory");
        return services.BuildServiceProvider();
    }

    private IModuleEnablementStore BuildEnablementStore()
    {
        var store = new InMemoryModuleEnablementStore();
        foreach (var tenantId in new[] { _tenantA, _tenantB })
        {
            foreach (var moduleName in new[] { "qdrant-rag", "qdrant-memory", "neo4j-rag", "neo4j-memory" })
            {
                store.UpsertAsync(
                    new ModuleEnablementRecord(tenantId, moduleName, IsEnabled: true, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"));
            }
        }

        return store;
    }

    private ICapabilityBackendBindingStore BuildBindingStore()
    {
        var store = new InMemoryCapabilityBackendBindingStore();
        store.UpsertAsync(_tenantA, ModuleCategory.VectorStorage, CapabilityRetrieval, "qdrant-rag");
        store.UpsertAsync(_tenantA, ModuleCategory.VectorStorage, CapabilityMemory, "qdrant-memory");
        store.UpsertAsync(_tenantA, ModuleCategory.GraphStorage, CapabilityRetrieval, "neo4j-rag");
        store.UpsertAsync(_tenantA, ModuleCategory.GraphStorage, CapabilityMemory, "neo4j-memory");

        // Crossed: tenant B's RAG lands on the "memory" clusters and vice versa.
        store.UpsertAsync(_tenantB, ModuleCategory.VectorStorage, CapabilityRetrieval, "qdrant-memory");
        store.UpsertAsync(_tenantB, ModuleCategory.VectorStorage, CapabilityMemory, "qdrant-rag");
        store.UpsertAsync(_tenantB, ModuleCategory.GraphStorage, CapabilityRetrieval, "neo4j-memory");
        store.UpsertAsync(_tenantB, ModuleCategory.GraphStorage, CapabilityMemory, "neo4j-rag");
        return store;
    }

    private static IGraphStoreHandle CreateInMemoryDefault()
        => new DefaultGraphStoreHandle(new InMemoryGraphDocumentStore(), new GraphRetrievalBackend(new InMemoryGraphDocumentStore()));

    /// <summary>
    /// Sentinel default that fails loudly if the resolver ever falls back to it in this
    /// scenario (it must only be reached for an empty tenant id or an unknown module).
    /// </summary>
    private sealed class UnreachableVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The capstone scenario must never fall back to the default vector store.");
    }

    private static GraphDocument CreateDocument(string tenantId, string fileName)
    {
        var id = Guid.CreateVersion7();
        return new GraphDocument(
            id,
            tenantId,
            "Capstone policy",
            fileName,
            [
                new GraphChunk($"{id}-0", 0, "A document bound to one graph namespace.", "Policies", "paragraph")
            ]);
    }
}
