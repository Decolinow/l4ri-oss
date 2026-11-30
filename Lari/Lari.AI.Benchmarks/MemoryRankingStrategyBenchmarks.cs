using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;

namespace Lari.AI.Benchmarks;

/// <summary>
/// M8: benchmarks comparing the three main
/// ranking strategies (ScoreMerge, ReciprocalRankFusion, GraphBoosted)
/// to justify which becomes the recommended default per tier combination.
/// </summary>
[MemoryDiagnoser]
public class MemoryRankingStrategyBenchmarks
{
    private IMemoryService _scoreMergeService = null!;
    private IMemoryService _rrfService = null!;
    private IMemoryService _graphBoostedService = null!;

    [GlobalSetup]
    public void Setup()
    {
        var ftBackend = new InMemoryFullTextMemoryBackend();
        var vectorBackend = new StubMemoryBackend("vector")
        {
            StubResults = GenerateResults("vector", 20)
        };
        var graphBackend = new StubMemoryBackend("graph")
        {
            StubResults = GenerateResults("graph", 15)
        };

        Seed(ftBackend, "ft", 25);

        var scoreMergeRanker = new ScoreMergeRanker();
        var rrfRanker = new FusedMemoryRanker(new Lari.AI.Runtime.Retrieval.Fusion.ReciprocalRankFusion());

        _scoreMergeService = new CompositeMemoryService(
            [ftBackend, vectorBackend, graphBackend],
            rankers: [scoreMergeRanker]);

        _rrfService = new CompositeMemoryService(
            [ftBackend, vectorBackend, graphBackend],
            rankingPolicyStore: new FixedRankingPolicyStore(MemoryRankingStrategyKind.ReciprocalRankFusion),
            rankers: [scoreMergeRanker, rrfRanker]);

        _graphBoostedService = new CompositeMemoryService(
            [ftBackend, vectorBackend, graphBackend],
            rankingPolicyStore: new FixedRankingPolicyStore(MemoryRankingStrategyKind.GraphBoosted),
            rankers: [scoreMergeRanker, rrfRanker, new StubGraphBoostedRanker()]);
    }

    [Benchmark(Baseline = true)]
    public async Task<IReadOnlyList<MemorySearchResult>> ScoreMerge_ThreeBackends()
        => await _scoreMergeService.SearchAsync("tenant-1", "user-1", "test query", limit: 10);

    [Benchmark]
    public async Task<IReadOnlyList<MemorySearchResult>> RRF_ThreeBackends()
        => await _rrfService.SearchAsync("tenant-1", "user-1", "test query", limit: 10);

    [Benchmark]
    public async Task<IReadOnlyList<MemorySearchResult>> GraphBoosted_ThreeBackends()
        => await _graphBoostedService.SearchAsync("tenant-1", "user-1", "test query", limit: 10);

    private static IReadOnlyList<MemorySearchResult> GenerateResults(string prefix, int count)
    {
        var results = new List<MemorySearchResult>(count);
        for (var i = 0; i < count; i++)
        {
            results.Add(new MemorySearchResult(
                $"{prefix}-mem-{i}",
                $"{prefix} content {i}",
                0.9 - (i * 0.02),
                "session-1",
                "general",
                3,
                $"{prefix} match",
                DateTimeOffset.UtcNow.AddMinutes(-i)));
        }
        return results;
    }

    private static void Seed(InMemoryFullTextMemoryBackend backend, string prefix, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var mem = new UserMemory(
                $"{prefix}-mem-{i}",
                $"Memory content {i} for {prefix} with some searchable terms",
                "tenant-1", "user-1", "session-1", "run-1", "general",
                3, "seed", DateTimeOffset.UtcNow.AddMinutes(-i));
            backend.SaveAsync(mem).Wait();
        }
    }

    private sealed class StubMemoryBackend : IMemoryBackend
    {
        public StubMemoryBackend(string name)
        {
            BackendName = name;
        }

        public string BackendName { get; }
        public ModuleCategory? RequiredCategory => null;
        public IReadOnlyList<MemorySearchResult> StubResults { get; init; } = [];

        public Task SaveAsync(UserMemory memory, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken ct = default)
            => Task.FromResult(StubResults);
        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class StubGraphBoostedRanker : IMemoryResultRanker
    {
        public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.GraphBoosted;

        public IReadOnlyList<MemorySearchResult> Rank(
            IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
            MemoryRankingPolicy policy)
        {
            var all = resultsByBackend.Values.SelectMany(r => r).ToList();
            return all.OrderByDescending(r => r.Score).Take(policy.FinalTopK).ToList();
        }
    }

    private sealed class FixedRankingPolicyStore : IMemoryRankingPolicyStore
    {
        private readonly MemoryRankingStrategyKind _strategy;

        public FixedRankingPolicyStore(MemoryRankingStrategyKind strategy)
        {
            _strategy = strategy;
        }

        public Task<MemoryRankingPolicy> GetAsync(string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
        {
            var policy = MemoryRankingPolicy.CreateDefault(tenantId) with { Strategy = _strategy };
            return Task.FromResult(policy);
        }

        public Task UpsertAsync(MemoryRankingPolicy policy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
