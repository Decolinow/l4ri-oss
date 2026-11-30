using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class VectorStoreResolutionBenchmarks
{
    private TenantAwareVectorStoreResolver _resolver = null!;
    private const string TenantId = "tenant-1";

    [GlobalSetup]
    public void Setup()
    {
        var defaultStore = new StubVectorStore();
        var activeProvider = new DefaultActiveVectorStoreProvider(
            new InMemoryModuleRegistry(
                [new ModuleDescriptor("test-store", ModuleCategory.VectorStorage, "Test")]),
            new InMemoryModuleEnablementStore());
        var factories = new List<IVectorStoreFactory> { new StubVectorStoreFactory() };

        _resolver = new TenantAwareVectorStoreResolver(
            defaultStore, activeProvider, factories);
    }

    [Benchmark(Baseline = true)]
    public async Task<IVectorStore?> Resolve_Cached()
        => await _resolver.ResolveAsync(TenantId, "retrieval");

    [Benchmark]
    public async Task<IVectorStore?> Resolve_NoActiveStore_CacheMiss()
    {
        var emptyProvider = new DefaultActiveVectorStoreProvider(
            new InMemoryModuleRegistry([]),
            new InMemoryModuleEnablementStore());
        var resolver = new TenantAwareVectorStoreResolver(
            new StubVectorStore(), emptyProvider, []);
        return await resolver.ResolveAsync(TenantId, "retrieval");
    }

    private sealed class StubVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);
        public Task DeleteAsync(string collectionName, string id, CancellationToken ct = default) => Task.CompletedTask;
        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubVectorStoreFactory : IVectorStoreFactory
    {
        public string ModuleName => "test-store";
        public IVectorStore CreateStore(string moduleName, IReadOnlyDictionary<string, string> config) => new StubVectorStore();
    }
}
