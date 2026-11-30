using System.Diagnostics.Metrics;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// The order of the memory search pipeline: raw score floor, ranking of the whole pool, graph boost, rerank of the best candidates and the
/// cut last, with the strategy that ran reported truthfully.
/// </summary>
[Collection(ProcessWideStateCollection.Name)]
public sealed class MemorySearchPipelineTests
{
    private static readonly CancellationToken Token = TestContext.Current.CancellationToken;

    private static MemorySearchResult Hit(string id, double score, int importance = 3, DateTimeOffset? createdAt = null)
        => new(id, $"content {id}", score, "session-1", "preference", importance, "reason", createdAt ?? DateTimeOffset.UtcNow);

    private static async Task<InMemoryMemoryRankingPolicyStore> StoreAsync(Func<MemoryRankingPolicy, MemoryRankingPolicy> configure)
    {
        var store = new InMemoryMemoryRankingPolicyStore();
        await store.UpsertAsync(configure(MemoryRankingPolicy.CreateDefault("tenant-a")), Token);
        return store;
    }

    [Fact]
    public async Task Rerank_SeesTheCandidatesBeyondTheFinalCutAndCanPromoteOne()
    {
        // The pool holds ten memories, the search returns two: the reranker must be able to pull the ninth into the result.
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = Enumerable.Range(1, 10).Select(i => Hit($"m{i}", 1.0 - i / 20.0)).ToArray()
        };
        var reranker = new OrderingReranker(["m9", "m1"]);
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { FinalTopK = 2, EnableCrossEncoderRerank = true }),
            reranker: new MemoryRerankerAdapter(reranker));

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: Token);

        Assert.Equal(["m9", "m1"], results.Select(r => r.Id).ToArray());
        Assert.Equal(10, reranker.CandidatesSeen);
    }

    [Fact]
    public async Task Rerank_OnlyReordersAndKeepsTheRetrievalScores()
    {
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Hit("a", 0.9), Hit("b", 0.3)]
        };
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { EnableCrossEncoderRerank = true }),
            reranker: new MemoryRerankerAdapter(new OrderingReranker(["b", "a"])));

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(["b", "a"], results.Select(r => r.Id).ToArray());
        Assert.Equal(0.3, results[0].Score, 9);
        Assert.Equal(0.9, results[1].Score, 9);
    }

    [Fact]
    public async Task Rerank_TheCandidateWindowFollowsThePolicyButNeverTheCut()
    {
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = Enumerable.Range(1, 30).Select(i => Hit($"m{i}", 1.0 - i / 40.0)).ToArray()
        };
        var reranker = new OrderingReranker([]);
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { FinalTopK = 8, EnableCrossEncoderRerank = true, RerankCandidates = 3 }),
            reranker: new MemoryRerankerAdapter(reranker));

        await service.SearchAsync("tenant-a", "user-1", "query", limit: 8, cancellationToken: Token);

        Assert.Equal(8, reranker.CandidatesSeen);
    }

    [Fact]
    public async Task Rerank_AFailureKeepsTheRankedOrderAndCountsTheOutcome()
    {
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.8)] };
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { EnableCrossEncoderRerank = true }),
            reranker: new MemoryRerankerAdapter(new ThrowingMemoryReranker()));

        using var counts = new OutcomeCounter("lari.memory.rerank", "outcome");
        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(["a", "b"], results.Select(r => r.Id).ToArray());
        Assert.True(counts.Count("failed") >= 1);
    }

    [Fact]
    public async Task Rerank_AProviderWithoutAClientKeepsTheOrderAndCountsUnavailable()
    {
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.8)] };
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { EnableCrossEncoderRerank = true, RerankModelId = "missing" }),
            rerankerProvider: new FixedMemoryRerankerProvider(null));

        using var counts = new OutcomeCounter("lari.memory.rerank", "outcome");
        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(["a", "b"], results.Select(r => r.Id).ToArray());
        Assert.True(counts.Count("unavailable") >= 1);
    }

    [Fact]
    public async Task Rerank_TheModelOfThePolicyIsPassedToTheProviderWithTheTenant()
    {
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.8)] };
        var provider = new CapturingRerankerProvider();
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { EnableCrossEncoderRerank = true, RerankModelId = "cheap-judge" }),
            rerankerProvider: provider);

        await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(("tenant-a", "cheap-judge"), provider.Requested);
    }

    [Fact]
    public async Task Rerank_AUsedUpBudgetThatReturnsTheCandidatesUntouchedKeepsTheOrder()
    {
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.8)] };
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { EnableCrossEncoderRerank = true }),
            reranker: new MemoryRerankerAdapter(new PassThroughReranker()));

        using var counts = new OutcomeCounter("lari.memory.rerank", "outcome");
        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(["a", "b"], results.Select(r => r.Id).ToArray());
        Assert.True(counts.Count("blocked") >= 1);
    }

    [Fact]
    public async Task MinScore_IsAFloorOnTheRawTierScoreForEveryStrategy()
    {
        // Rank fusion scores are small: a floor of 0.4 on the fused score would drop everything, a floor on the tier score keeps the good one.
        var fulltext = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("good", 0.8), Hit("poor", 0.2)] };
        var vector = new RecordingMemoryBackend("vector", Lari.AI.Core.Modules.Domain.ModuleCategory.VectorStorage)
        {
            SearchResults = [Hit("good", 0.7), Hit("poor", 0.3)]
        };
        var service = new CompositeMemoryService(
            [fulltext, vector],
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = MemoryRankingStrategyKind.ReciprocalRankFusion, MinScore = 0.4 }),
            rankers: [new ReciprocalRankFusionMemoryRanker(), new ScoreMergeRanker()]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal("good", Assert.Single(results).Id);
    }

    [Fact]
    public async Task MinScore_ARecencyBoostDoesNotBringBackAMemoryBelowTheFloor()
    {
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Hit("fresh-but-irrelevant", 0.2, importance: 5, createdAt: DateTimeOffset.UtcNow), Hit("relevant", 0.5, importance: 1, createdAt: DateTimeOffset.UtcNow.AddDays(-30))]
        };
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with
            {
                Strategy = MemoryRankingStrategyKind.RecencyImportance,
                MinScore = 0.3,
                RecencyHalfLifeHours = 24,
                ImportanceWeight = 0.5
            }),
            rankers: [new RecencyImportanceRanker(), new ScoreMergeRanker()]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal("relevant", Assert.Single(results).Id);
    }

    [Theory]
    [InlineData(MemoryRankingStrategyKind.ScoreMerge)]
    [InlineData(MemoryRankingStrategyKind.RecencyImportance)]
    [InlineData(MemoryRankingStrategyKind.WeightedFusion)]
    [InlineData(MemoryRankingStrategyKind.ReciprocalRankFusion)]
    [InlineData(MemoryRankingStrategyKind.GraphBoosted)]
    public async Task EveryStrategyRunsTheRankerItNames(MemoryRankingStrategyKind strategy)
    {
        var audit = new InMemoryMemoryAuditStore();
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9)] };
        var services = new ServiceCollection();
        services.AddLariMemoryRanking();
        using var provider = services.BuildServiceProvider();
        var service = new CompositeMemoryService(
            [backend],
            auditStore: audit,
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = strategy }),
            rankers: provider.GetServices<IMemoryResultRanker>(),
            graphRecall: new FakeRecall(enabled: true, []));

        await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        var search = (await audit.ListAsync("tenant-a", "user-1", 10, Token)).Single(entry => entry.Action == MemoryAuditAction.Search);
        Assert.Equal(strategy.ToString(), search.ResolvedStrategy);
    }

    [Fact]
    public async Task GraphBoosted_BoostsTheMemoriesTheGraphLinksToTheQuery()
    {
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Hit("plain", 0.60), Hit("linked", 0.55)]
        };
        var recall = new FakeRecall(enabled: true, [new MemoryGraphRecallHit("linked", 1.0, ["acme"], ViaRelation: false)]);
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = MemoryRankingStrategyKind.GraphBoosted }),
            rankers: [new GraphBoostedMemoryRanker(), new ScoreMergeRanker()],
            graphRecall: recall);

        var results = await service.SearchAsync("tenant-a", "user-1", "what about acme", cancellationToken: Token);

        Assert.Equal("linked", results[0].Id);
        Assert.True(results[0].Score > 0.55);
        Assert.Equal(1, recall.Calls);
    }

    [Fact]
    public async Task SearchAudit_RecordsTheTierScoresTheFusedScoreAndTheFinalScoreOfTheFirstMemory()
    {
        var audit = new InMemoryMemoryAuditStore();
        var fulltext = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.5)] };
        var vector = new RecordingMemoryBackend("vector", Lari.AI.Core.Modules.Domain.ModuleCategory.VectorStorage)
        {
            SearchResults = [Hit("a", 0.8), Hit("b", 0.4)]
        };
        // The graph recall lifts "b" above "a": the final score of the first memory is its fused score plus the boost.
        var recall = new FakeRecall(enabled: true, [new MemoryGraphRecallHit("b", 1.0, ["acme"], ViaRelation: false)]);
        var service = new CompositeMemoryService(
            [fulltext, vector],
            auditStore: audit,
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = MemoryRankingStrategyKind.ReciprocalRankFusion }),
            rankers: [new ReciprocalRankFusionMemoryRanker(), new ScoreMergeRanker()],
            graphRecall: recall);

        var results = await service.SearchAsync("tenant-a", "user-1", "what about acme", cancellationToken: Token);

        Assert.Equal("b", results[0].Id);
        var search = (await audit.ListAsync("tenant-a", "user-1", 10, Token)).Single(entry => entry.Action == MemoryAuditAction.Search);
        Assert.Equal(["fulltext", "vector"], search.PerBackendScores!.Keys.Order().ToArray());
        Assert.Equal(0.5, search.PerBackendScores["fulltext"]);
        Assert.Equal(0.4, search.PerBackendScores["vector"]);
        Assert.Equal(2, search.ReturnedCount);
        Assert.Equal(results[0].Score, search.FinalScore);
        Assert.NotNull(search.FusedScore);
        Assert.NotEqual(0.5, search.FusedScore);
        Assert.NotEqual(0.4, search.FusedScore);
        Assert.Equal(search.FusedScore!.Value + 0.2, search.FinalScore!.Value, 9);
    }

    [Fact]
    public async Task SearchAudit_ASearchThatReturnsNothingRecordsAZeroCountAndNoScores()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")], auditStore: audit);

        await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        var search = (await audit.ListAsync("tenant-a", "user-1", 10, Token)).Single(entry => entry.Action == MemoryAuditAction.Search);
        Assert.Equal(0, search.ReturnedCount);
        Assert.Null(search.PerBackendScores);
        Assert.Null(search.FusedScore);
        Assert.Null(search.FinalScore);
    }

    [Fact]
    public async Task GraphBoosted_WithTheRecallOffRunsScoreMergeVisiblyAndCostsNoModelCall()
    {
        var audit = new InMemoryMemoryAuditStore();
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9), Hit("b", 0.5)] };
        var service = new CompositeMemoryService(
            [backend],
            auditStore: audit,
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = MemoryRankingStrategyKind.GraphBoosted }),
            rankers: [new GraphBoostedMemoryRanker(), new ScoreMergeRanker()],
            graphRecall: new FakeRecall(enabled: false, []));

        using var degraded = new OutcomeCounter("lari.memory.ranking.degraded", "reason");
        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal(["a", "b"], results.Select(r => r.Id).ToArray());
        var search = (await audit.ListAsync("tenant-a", "user-1", 10, Token)).Single(entry => entry.Action == MemoryAuditAction.Search);
        Assert.Equal("ScoreMerge", search.ResolvedStrategy);
        Assert.True(degraded.Count("graph_recall_disabled") >= 1);
    }

    [Fact]
    public async Task AMissingRankerDegradesWithAMetricAndTheAuditNamesWhatRan()
    {
        var audit = new InMemoryMemoryAuditStore();
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9)] };
        var service = new CompositeMemoryService(
            [backend],
            auditStore: audit,
            rankingPolicyStore: await StoreAsync(p => p with { Strategy = MemoryRankingStrategyKind.WeightedFusion }),
            rankers: [new ScoreMergeRanker()]);

        using var degraded = new OutcomeCounter("lari.memory.ranking.degraded", "reason");
        await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        var search = (await audit.ListAsync("tenant-a", "user-1", 10, Token)).Single(entry => entry.Action == MemoryAuditAction.Search);
        Assert.Equal("ScoreMerge", search.ResolvedStrategy);
        Assert.True(degraded.Count("ranker_not_registered") >= 1);
    }

    [Fact]
    public async Task TheBackendsAreAskedForTopKPerBackendUpToFiftyAndTheResultIsCutToTwentyAtMost()
    {
        var backend = new LimitRecordingBackend();
        var service = new CompositeMemoryService(
            [backend],
            rankingPolicyStore: await StoreAsync(p => p with { TopKPerBackend = 100, FinalTopK = 50 }));

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 100, cancellationToken: Token);

        Assert.Equal(MemoryRetrievalLimits.MaxTopKPerBackend, backend.LimitSeen);
        Assert.Equal(MemoryRetrievalLimits.MaxFinalTopK, results.Count);
    }

    [Fact]
    public async Task ATierFailureIsCountedAndTheOtherTierStillAnswers()
    {
        var failing = new FailingMemoryBackend("vector", Lari.AI.Core.Modules.Domain.ModuleCategory.VectorStorage);
        var backend = new RecordingMemoryBackend("fulltext") { SearchResults = [Hit("a", 0.9)] };
        var service = new CompositeMemoryService([backend, failing]);

        using var tiers = new OutcomeCounter("lari.memory.tier.errors", "tier");
        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.Equal("a", Assert.Single(results).Id);
        Assert.True(tiers.Count("vector") >= 1);
    }

    [Fact]
    public async Task AnEmptySearchIsCounted()
    {
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")]);

        using var empty = new OutcomeCounter("lari.memory.search.empty", "none");
        await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: Token);

        Assert.True(empty.Total >= 1);
    }

    private sealed class OrderingReranker(string[] order) : IReranker
    {
        public string Name => "ordering";
        public int CandidatesSeen { get; private set; }

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
        {
            CandidatesSeen = candidates.Count;
            var first = order.Select(id => candidates.FirstOrDefault(c => c.Id == id)).Where(c => c is not null).Select(c => c!);
            var rest = candidates.Where(c => !order.Contains(c.Id));
            return Task.FromResult<IReadOnlyList<RankedResult>>(first.Concat(rest).ToList());
        }
    }

    private sealed class PassThroughReranker : IReranker
    {
        public string Name => "pass-through";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
            => Task.FromResult(candidates);
    }

    private sealed class CapturingRerankerProvider : IMemoryRerankerProvider
    {
        public (string Tenant, string? Model)? Requested { get; private set; }

        public ValueTask<MemoryRerankerAdapter?> ResolveAsync(string tenantId, string? modelId, CancellationToken cancellationToken = default)
        {
            Requested = (tenantId, modelId);
            return new ValueTask<MemoryRerankerAdapter?>((MemoryRerankerAdapter?)null);
        }
    }

    private sealed class FakeRecall(bool enabled, IReadOnlyList<MemoryGraphRecallHit> hits) : IMemoryGraphRecall
    {
        public int Calls { get; private set; }
        public bool Enabled => enabled;
        public double Boost => 0.2;
        public int MaxAdded => 0;

        public Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(hits);
        }
    }

    private sealed class LimitRecordingBackend : IMemoryBackend
    {
        public int LimitSeen { get; private set; }
        public string BackendName => "fulltext";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
        {
            LimitSeen = limit;
            return Task.FromResult<IReadOnlyList<MemorySearchResult>>(
                Enumerable.Range(1, 60).Select(i => Hit($"m{i}", 1.0 - i / 100.0)).ToArray());
        }

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    /// <summary>Sums the measurements of one counter by the value of one tag. The meter is process wide, so tests compare counts with "at least".</summary>
    private sealed class OutcomeCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _byTag = new();

        public long Total { get; private set; }

        public OutcomeCounter(string instrumentName, string tagName)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == instrumentName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
            {
                string? value = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == tagName)
                    {
                        value = tag.Value?.ToString();
                    }
                }

                lock (_byTag)
                {
                    Total += measurement;
                    if (value is not null)
                    {
                        _byTag[value] = _byTag.GetValueOrDefault(value) + measurement;
                    }
                }
            });
            _listener.Start();
        }

        public long Count(string tagValue)
        {
            lock (_byTag)
            {
                return _byTag.GetValueOrDefault(tagValue);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}
