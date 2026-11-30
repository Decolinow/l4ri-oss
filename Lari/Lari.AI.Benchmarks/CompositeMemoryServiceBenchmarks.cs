using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class CompositeMemoryServiceBenchmarks
{
    private IMemoryService _service1Backend = null!;
    private IMemoryService _service2Backends = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ft1 = new InMemoryFullTextMemoryBackend();
        _service1Backend = new CompositeMemoryService([ft1]);

        var ft2 = new InMemoryFullTextMemoryBackend();
        var vectorBackend = new StubMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            StubResults =
            [
                new MemorySearchResult("mem-v1", "vector content", 0.92, "session-1", "general", 3, "vector match", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-v2", "more vector", 0.85, "session-1", "general", 4, "vector match", DateTimeOffset.UtcNow)
            ]
        };
        _service2Backends = new CompositeMemoryService([ft2, vectorBackend]);

        Seed(ft1, "ft", 3);
        Seed(ft2, "ft", 3);
    }

    [Benchmark(Baseline = true)]
    public async Task<IReadOnlyList<MemorySearchResult>> Search_SingleBackend()
        => await _service1Backend.SearchAsync("tenant-1", "user-1", "test query", limit: 5);

    [Benchmark]
    public async Task<IReadOnlyList<MemorySearchResult>> Search_TwoBackends()
        => await _service2Backends.SearchAsync("tenant-1", "user-1", "test query", limit: 5);

    private static void Seed(InMemoryFullTextMemoryBackend backend, string prefix, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var mem = new UserMemory(
                $"{prefix}-mem-{i}", $"Memory content {i} for {prefix}",
                "tenant-1", "user-1", "session-1", "run-1", "general",
                3, "seed", DateTimeOffset.UtcNow.AddMinutes(-i));
            backend.SaveAsync(mem).Wait();
        }
    }

    private sealed class StubMemoryBackend : IMemoryBackend
    {
        public StubMemoryBackend(string name, ModuleCategory? category)
        {
            BackendName = name;
            RequiredCategory = category;
        }

        public string BackendName { get; }
        public ModuleCategory? RequiredCategory { get; }
        public IReadOnlyList<MemorySearchResult> StubResults { get; init; } = [];

        public Task SaveAsync(UserMemory memory, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken ct = default)
            => Task.FromResult(StubResults);
        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken ct = default) => Task.FromResult(true);
    }
}
