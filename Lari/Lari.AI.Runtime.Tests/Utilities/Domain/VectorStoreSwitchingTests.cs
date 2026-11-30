using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Lari.AI.VectorStorage.InMemory.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// with only Qdrant ever implemented,
/// <c>TenantAwareVectorStoreResolver</c>/the <c>active-vector-store</c> admin
/// endpoint had only ever run against one <see cref="IVectorStore"/> â€”
/// unproven that resolution/switching is actually generic rather than
/// Qdrant-shaped. This exercises the full path with two implementations: a
/// stand-in "qdrant" (a fake â€” a live Qdrant instance is out of reach for
/// the deterministic default suite) and the real, production
/// <see cref="InMemoryVectorStore"/>/<see cref="InMemoryVectorStoreFactory"/>
/// from <c>Lari.AI.VectorStorage.InMemory</c>.
/// </summary>
public sealed class VectorStoreSwitchingTests
{
    [Fact]
    public async Task SwitchingActiveVectorStore_RoutesSubsequentIngestAndQueryToTheNewlyActiveStore()
    {
        const string tenantId = "tenant-a";
        var qdrantStandIn = new TestVectorStore();
        var inMemoryStore = new InMemoryVectorStore();

        // Both descriptors declare a parameter with a DefaultValue â€”
        // TenantAwareVectorStoreResolver falls back to the default store
        // whenever a module resolves to zero config values (P4), so a
        // descriptor with no resolvable parameter at all could never
        // actually become the tenant's active store. Mirrors how the real
        // Qdrant/InMemory descriptors are shaped (Host/Mode DefaultValue).
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
            {
                Parameters = [new ModuleParameterDefinition("Host", "Host", "test", IsRequired: false, IsSecret: false, DefaultValue: "localhost")]
            },
            new ModuleDescriptor("in-memory-vector", ModuleCategory.VectorStorage, "In-Memory Vector Store")
            {
                Parameters = [new ModuleParameterDefinition("Mode", "Mode", "test", IsRequired: false, IsSecret: false, DefaultValue: "in-process")]
            }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(tenantId, "qdrant", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(tenantId, "in-memory-vector", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            tenantId, "_system", "active_vector_store", "qdrant",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), cancellationToken: TestContext.Current.CancellationToken);

        var activeVectorStoreProvider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, configStore);
        var embeddings = new CapturingEmbeddingGenerator();
        var resolver = new TenantAwareVectorStoreResolver(
            qdrantStandIn,
            activeVectorStoreProvider,
            [
                new StubVectorStoreFactory("qdrant", qdrantStandIn),
                new InMemoryVectorStoreFactory(inMemoryStore)
            ],
            configStore,
            encryptionService: null,
            moduleRegistry);

        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog,
            qdrantStandIn,
            new DefaultRagService(qdrantStandIn, embeddings),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablement,
            activeVectorStoreProvider: activeVectorStoreProvider,
            vectorStoreResolver: resolver,
            ragServiceFactory: new DefaultRagServiceFactory(embeddings));

        var collection = await service.CreateCollectionAsync(
            tenantId,
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);

        // Ingest #1: active module is "qdrant" â€” must land in qdrantStandIn only.
        await service.AddDocumentAsync(
            collection.Id,
            tenantId,
            new SaveRagDocumentCommand(
                "First doc", null, [], 1, "a.txt", "text/plain", "alpha bravo charlie"), cancellationToken: TestContext.Current.CancellationToken);

        // TestVectorStore.SearchAsync returns a canned SearchResults list
        // rather than really matching Records â€” good enough as a stand-in
        // for "qdrant" on the ingest-routing side (asserted via .Records
        // below), but not for proving query scoping, so the meaningful
        // round-trip search assertion happens on the real InMemoryVectorStore
        // leg after the switch instead.
        Assert.NotEmpty(qdrantStandIn.Records);

        // Switch the tenant's active VectorStorage module.
        await configStore.UpsertAsync(new ModuleConfigValue(
            tenantId, "_system", "active_vector_store", "in-memory-vector",
            IsSecret: false, UpdatedAt: DateTimeOffset.UtcNow, UpdatedBy: "test"), cancellationToken: TestContext.Current.CancellationToken);

        // Ingest #2: active module is now "in-memory-vector" â€” must land in
        // the real InMemoryVectorStore, not qdrantStandIn (which must stay
        // exactly as it was after ingest #1 â€” no duplicate/stale write).
        var qdrantRecordCountAfterFirstIngest = qdrantStandIn.Records.Count;
        await service.AddDocumentAsync(
            collection.Id,
            tenantId,
            new SaveRagDocumentCommand(
                "Second doc", null, [], 1, "b.txt", "text/plain", "delta echo foxtrot"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(qdrantRecordCountAfterFirstIngest, qdrantStandIn.Records.Count);

        var inMemoryResults = await inMemoryStore.SearchAsync(
            collection.VectorStoreName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f]), Limit: 20), cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEmpty(inMemoryResults);

        // A query issued after the switch is scoped to the now-active store
        // (in-memory), not the stale one (qdrant) â€” the actual point of this
        // test per the acceptance criteria.
        var resultsAfterSwitch = await service.SearchAsync(collection.Id, tenantId, "delta", limit: 5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEmpty(resultsAfterSwitch);
    }

    private sealed class StubVectorStoreFactory(string moduleName, IVectorStore store) : IVectorStoreFactory
    {
        public string ModuleName => moduleName;

        public IVectorStore CreateStore(string name, IReadOnlyDictionary<string, string> config) => store;
    }
}
