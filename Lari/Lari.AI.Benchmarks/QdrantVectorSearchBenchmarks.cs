using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.VectorStorage.Qdrant.Storage;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class QdrantVectorSearchBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private QdrantVectorStore _store = null!;
    private const string CollectionName = "bench_collection";
    private bool _disposed;

    [Params(1_000, 10_000)]
    public int VectorCount { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartQdrantAsync();
        var client = _fixture.GetQdrantClient();
        _store = new QdrantVectorStore(client);

        await _store.CreateCollectionAsync(CollectionName, 128, VectorDistance.Cosine);

        var rng = new Random(42);
        var records = new List<VectorRecord>(VectorCount);
        for (var i = 0; i < VectorCount; i++)
        {
            var vector = new float[128];
            for (var j = 0; j < 128; j++)
                vector[j] = (float)(rng.NextDouble() * 2 - 1);

            records.Add(new VectorRecord($"vec-{i}", vector.AsMemory()));
        }
        await _store.UpsertAsync(CollectionName, records);
    }

    [Benchmark(Baseline = true)]
    public async Task SearchTop5()
    {
        var queryVector = Enumerable.Repeat(0.1f, 128).ToArray();
        var searchParams = new VectorSearchParams(queryVector.AsMemory(), Limit: 5);
        await _store.SearchAsync(CollectionName, searchParams);
    }

    [Benchmark]
    public async Task SearchTop20()
    {
        var queryVector = Enumerable.Repeat(0.1f, 128).ToArray();
        var searchParams = new VectorSearchParams(queryVector.AsMemory(), Limit: 20);
        await _store.SearchAsync(CollectionName, searchParams);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
