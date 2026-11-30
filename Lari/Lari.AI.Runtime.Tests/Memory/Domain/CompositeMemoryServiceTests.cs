using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// Covers <see cref="CompositeMemoryService"/>'s backend orchestration:
/// which backends participate in a call, and how search results merge
/// across them. Policy/audit behavior (unaffected by which backends exist)
/// is covered separately in <c>MemoryGovernanceTests</c>.
///
/// This is the implementation of the design requested directly: memory
/// works out of the box via the always-on full-text tier (no module
/// needed, core storage), and gains semantic search from the vector tier
/// only once a VectorStorage module is enabled for the tenant — see
/// </summary>
public sealed class CompositeMemoryServiceTests
{
    [Fact]
    public void Constructor_WithNoBackends_Throws()
    {
        Assert.Throws<InvalidOperationException>(
            () => new CompositeMemoryService([]));
    }

    [Fact]
    public async Task SaveAsync_WithOnlyACoreBackendAndNoModulesConfigured_Succeeds()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var service = new CompositeMemoryService([fulltext]);

        var saved = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fulltext.Saved);
        Assert.Equal(saved.Id, fulltext.Saved[0].Id);
    }

    [Fact]
    public async Task SaveAsync_WithCategoryBackendDisabled_OnlyWritesToCoreBackend()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fulltext.Saved);
        Assert.Empty(vector.Saved);
    }

    [Fact]
    public async Task SaveAsync_WithCategoryBackendEnabled_WritesToBothBackends()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fulltext.Saved);
        Assert.Single(vector.Saved);
    }

    [Fact]
    public async Task SaveAsync_RecordsTheCategoryAndTheTiersWrittenInTheAuditEntry()
    {
        var audit = new InMemoryMemoryAuditStore();
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        var service = new CompositeMemoryService(
            [fulltext, vector], moduleRegistry: moduleRegistry, moduleEnablementStore: enablementStore, auditStore: audit);

        // The vector tier is off: only the full-text tier received the memory.
        var first = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var second = await service.SaveAsync(
            "tenant-a", "user-1",
            new SaveMemoryCommand("Likes tea.", "s", "r", "fact", 2, "why"),
            cancellationToken: TestContext.Current.CancellationToken);

        var entries = await audit.ListAsync("tenant-a", "user-1", 10, TestContext.Current.CancellationToken);
        var firstEntry = Assert.Single(entries, entry => entry.MemoryId == first.Id);
        var secondEntry = Assert.Single(entries, entry => entry.MemoryId == second.Id);
        Assert.Equal("preference", firstEntry.Category);
        Assert.Equal([MemoryTierKind.FullText], firstEntry.Tiers);
        Assert.Equal("fact", secondEntry.Category);
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], secondEntry.Tiers);
    }

    [Fact]
    public async Task SaveAsync_WhenLaterBackendFails_CompensatesEarlierBackendsAndThrows()
    {
        // backends are written to sequentially with
        // no cross-store transaction. If a later backend fails, the memory must
        // not be left inconsistent — silently present in the first backend but
        // missing from the second — so the service compensates by deleting from
        // every backend that already succeeded.
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new FailingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Single(fulltext.Saved);
        Assert.Single(fulltext.DeletedIds);
        Assert.Equal(fulltext.Saved[0].Id, fulltext.DeletedIds[0]);
        Assert.NotNull(ex.InnerException);
        Assert.IsType<NotSupportedException>(ex.InnerException);
    }

    [Fact]
    public async Task SaveAsync_WithNoModuleOfCategoryWired_SkipsTheCategoryBackend()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        // No VectorStorage module registered at all — not even a disabled one.
        var moduleRegistry = new InMemoryModuleRegistry([]);
        var enablementStore = new InMemoryModuleEnablementStore();
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fulltext.Saved);
        Assert.Empty(vector.Saved);
    }

    [Fact]
    public async Task SaveAsync_WithoutModuleEnforcementConfigured_TreatsEveryBackendAsActive()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var service = new CompositeMemoryService([fulltext, vector]);

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(fulltext.Saved);
        Assert.Single(vector.Saved);
    }

    [Fact]
    public async Task SearchAsync_MergesAndDedupesResultsAcrossActiveBackends()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "Prefers concise answers.", 0.5),
                Result("memory-2", "Uses .NET for backend services.", 0.4)
            ]
        };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults =
            [
                Result("memory-1", "Prefers concise answers.", 0.9), // higher score, same id — should win
                Result("memory-3", "Prefers TypeScript.", 0.7)
            ]
        };
        var service = new CompositeMemoryService([fulltext, vector]);

        var results = await service.SearchAsync("tenant-a", "user-1", "preferences", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, fulltext.SearchCallCount);
        Assert.Equal(1, vector.SearchCallCount);
        Assert.Equal(3, results.Count);
        Assert.Equal(["memory-1", "memory-3", "memory-2"], results.Select(r => r.Id).ToArray());
        Assert.Equal(0.9, results[0].Score);
    }

    [Fact]
    public async Task SearchAsync_RespectsLimitAfterMerging()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.9), Result("memory-2", "b", 0.8)]
        };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults = [Result("memory-3", "c", 0.95), Result("memory-4", "d", 0.7)]
        };
        var service = new CompositeMemoryService([fulltext, vector]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 2, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-3", results[0].Id);
        Assert.Equal("memory-1", results[1].Id);
    }

    [Fact]
    public async Task DeleteAsync_ReturnsTrueIfAnyActiveBackendDeletedIt()
    {
        var fulltext = new RecordingMemoryBackend("fulltext") { DeleteResult = false };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage) { DeleteResult = true };
        var service = new CompositeMemoryService([fulltext, vector]);

        var deleted = await service.DeleteAsync("tenant-a", "user-1", "memory-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Contains("memory-1", fulltext.DeletedIds);
        Assert.Contains("memory-1", vector.DeletedIds);
    }

    [Fact]
    public async Task DeleteAsync_AlsoDeletesFromABackendWhoseModuleIsDisabled()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: new InMemoryModuleEnablementStore());

        await service.DeleteAsync("tenant-a", "user-1", "memory-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("memory-1", vector.DeletedIds);
        Assert.Contains("memory-1", fulltext.DeletedIds);
    }

    [Fact]
    public async Task DeleteAsync_WhenOneBackendFails_DeletesFromTheOthersAndThrowsBeforeTheAuditIsMarked()
    {
        var failing = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            DeleteFailure = new NotSupportedException("Simulated backend failure.")
        };
        var fulltext = new RecordingMemoryBackend("fulltext");
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([failing, fulltext], auditStore: audit);
        var saved = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(
            () => service.DeleteAsync("tenant-a", "user-1", saved.Id, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(["vector"], error.FailedTiers);
        Assert.DoesNotContain(saved.Content, error.Message);
        Assert.Contains(saved.Id, fulltext.DeletedIds);
        var entries = await audit.ListAsync("tenant-a", "user-1", 10, TestContext.Current.CancellationToken);
        Assert.All(entries.Where(e => e.Action == MemoryAuditAction.Write), e => Assert.Null(e.DeletedAt));
    }

    [Fact]
    public async Task ListByUserAsync_ReturnsLiveWritesOnly()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var service = new CompositeMemoryService([backend], auditStore: new InMemoryMemoryAuditStore());
        var kept = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        var removed = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        await service.SaveAsync("tenant-a", "user-2", Command(), cancellationToken: TestContext.Current.CancellationToken);
        await service.DeleteAsync("tenant-a", "user-1", removed.Id, cancellationToken: TestContext.Current.CancellationToken);

        var listed = await service.ListByUserAsync("tenant-a", "user-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal([kept.Id], listed.Select(entry => entry.MemoryId));
    }

    [Fact]
    public async Task DeleteAllForUserAsync_DeletesEveryLiveMemory()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var service = new CompositeMemoryService([backend], auditStore: new InMemoryMemoryAuditStore());
        var first = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        var second = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        var other = await service.SaveAsync("tenant-a", "user-2", Command(), cancellationToken: TestContext.Current.CancellationToken);

        var count = await service.DeleteAllForUserAsync("tenant-a", "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(2, count);
        Assert.Contains(first.Id, backend.DeletedIds);
        Assert.Contains(second.Id, backend.DeletedIds);
        Assert.DoesNotContain(other.Id, backend.DeletedIds);
    }

    [Fact]
    public async Task ListByUserAsync_WithoutAnAuditStore_Throws()
    {
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ListByUserAsync("tenant-a", "user-1", cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DeleteAllForUserAsync("tenant-a", "user-1", TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// a graph-tier backend
    /// (<see cref="ModuleCategory.GraphStorage"/> — mirrors the real
    /// <c>Lari.AI.Graph.Neo4j</c> package's <c>RequiredCategory</c>) is
    /// picked up by <see cref="CompositeMemoryService"/> with zero
    /// orchestrator code changes, exactly as the vector tier already is —
    /// this is the acceptance bar §18.4.1's design was built to clear.
    /// Enabling the module includes its results in merged search output;
    /// disabling removes them.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithGraphStorageModuleEnabled_MergesGraphTierResults()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "Prefers concise answers.", 0.5)]
        };
        var graph = new RecordingMemoryBackend("graph", ModuleCategory.GraphStorage)
        {
            SearchResults = [Result("memory-2", "Related via SAME_SESSION.", 0.95)]
        };
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "neo4j", true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext, graph],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-2", results[0].Id);
        Assert.Equal(1, graph.SearchCallCount);
    }

    [Fact]
    public async Task SearchAsync_WithGraphStorageModuleDisabled_ExcludesGraphTierResults()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "Prefers concise answers.", 0.5)]
        };
        var graph = new RecordingMemoryBackend("graph", ModuleCategory.GraphStorage)
        {
            SearchResults = [Result("memory-2", "Related via SAME_SESSION.", 0.95)]
        };
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("neo4j", ModuleCategory.GraphStorage, "Neo4j")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        var service = new CompositeMemoryService(
            [fulltext, graph],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal("memory-1", results[0].Id);
        Assert.Equal(0, graph.SearchCallCount);
    }

    [Fact]
    public async Task SearchAsync_WithNoRankingPolicyStore_UsesScoreMergeByDefault()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.5),
                Result("memory-2", "b", 0.4)
            ]
        };
        var service = new CompositeMemoryService([fulltext]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-1", results[0].Id);
        Assert.Equal("memory-2", results[1].Id);
    }

    [Fact]
    public async Task SearchAsync_WithRankingPolicyStore_UsesPolicySettings()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.9),
                Result("memory-2", "b", 0.8),
                Result("memory-3", "c", 0.7),
                Result("memory-4", "d", 0.6),
                Result("memory-5", "e", 0.5)
            ]
        };
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with { FinalTopK = 2 };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService([fulltext], rankingPolicyStore: policyStore);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-1", results[0].Id);
        Assert.Equal("memory-2", results[1].Id);
    }

    [Fact]
    public async Task SearchAsync_WithCustomRankers_DegradesToAvailableStrategy()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.5),
                Result("memory-2", "b", 0.4)
            ]
        };
        var ranker = new StubRanker(MemoryRankingStrategyKind.RecencyImportance);
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            Strategy = MemoryRankingStrategyKind.GraphBoosted
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            rankers: [ranker]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-1", results[0].Id);
    }

    [Fact]
    public async Task SearchAsync_WithCustomRankersWithoutRequestedStrategy_FallsBackToScoreMerge()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.5),
                Result("memory-2", "b", 0.4)
            ]
        };
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            Strategy = MemoryRankingStrategyKind.GraphBoosted
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            rankers: []);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-1", results[0].Id);
    }

    [Fact]
    public async Task SearchAsync_WithQueryAwareRanker_UsesRankAsyncAndReceivesQuery()
    {
        // CompositeMemoryService must prefer
        // IQueryAwareMemoryResultRanker.RankAsync over the synchronous, query-less
        // Rank(...) stub when the selected ranker implements it (GraphBoostedRanker's
        // real boost logic needs the query text for entity extraction).
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var ranker = new QueryCapturingRanker(MemoryRankingStrategyKind.GraphBoosted);
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            Strategy = MemoryRankingStrategyKind.GraphBoosted
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            rankers: [ranker]);

        var results = await service.SearchAsync(
            "tenant-a", "user-1", "Azure pricing", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal("Azure pricing", ranker.ReceivedQuery);
    }

    [Fact]
    public async Task SearchAsync_WithGraphBoostedRankerAndDuplicateBackendResults_DedupesById()
    {
        // the previous GraphBoostedRanker.Rank stub returned every backend's
        // results concatenated with no dedup; the same memory surfacing from two
        // backends must not appear twice in the merged result.
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults = [Result("memory-1", "a", 0.9)]
        };
        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")]);
        var enablementStore = new InMemoryModuleEnablementStore();
        await enablementStore.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", "qdrant", true, DateTimeOffset.UtcNow, "test"),
            cancellationToken: TestContext.Current.CancellationToken);
        var ranker = new NoOpGraphBoostedStubRanker();
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            Strategy = MemoryRankingStrategyKind.GraphBoosted
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext, vector],
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablementStore,
            rankingPolicyStore: policyStore,
            rankers: [ranker]);

        var results = await service.SearchAsync(
            "tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        var single = Assert.Single(results);
        Assert.Equal(0.9, single.Score);
    }

    [Fact]
    public async Task SearchAsync_WithCrossEncoderRerankEnabled_InvokesReranker()
    {
        // MemoryRankingPolicy.EnableCrossEncoderRerank
        // used to be a dead admin knob — nothing invoked the configured reranker.
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.5),
                Result("memory-2", "b", 0.4)
            ]
        };
        var fakeReranker = new ReversingFakeReranker();
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            EnableCrossEncoderRerank = true
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            reranker: new MemoryRerankerAdapter(fakeReranker));

        var results = await service.SearchAsync(
            "tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(fakeReranker.Called);
        Assert.Equal(2, results.Count);
        Assert.Equal("memory-2", results[0].Id);
    }

    [Fact]
    public async Task SearchAsync_WithCrossEncoderRerankDisabled_DoesNotInvokeReranker()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var fakeReranker = new ReversingFakeReranker();
        var service = new CompositeMemoryService(
            [fulltext],
            reranker: new MemoryRerankerAdapter(fakeReranker));

        await service.SearchAsync(
            "tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(fakeReranker.Called);
    }

    [Fact]
    public async Task SearchAsync_QueriesMultipleBackendsConcurrentlyNotSequentially()
    {
        // backends used to be searched sequentially
        // (foreach + await), so total latency scaled with the number of active
        // backends. A concurrency probe records the maximum number of backends
        // observed executing SearchAsync at the same instant — sequential
        // execution can never exceed 1; concurrent execution reaches the full
        // backend count.
        var probe = new ConcurrencyProbe(expectedParticipants: 2);
        var backendA = new ConcurrencyProbeMemoryBackend("a", probe, [Result("mem-a", "a", 0.5)]);
        var backendB = new ConcurrencyProbeMemoryBackend("b", probe, [Result("mem-b", "b", 0.5)]);
        var service = new CompositeMemoryService([backendA, backendB]);

        await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, probe.MaxConcurrent);
    }

    [Fact]
    public async Task SearchAsync_WithUnregisteredStrategy_LogsDegradationWarning()
    {
        // degrading to a different ranking strategy
        // than the one configured used to be silent — no signal an operator
        // could use to notice a DI misconfiguration.
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var ranker = new StubRanker(MemoryRankingStrategyKind.ScoreMerge);
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        var policy = MemoryRankingPolicy.CreateDefault("tenant-a") with
        {
            Strategy = MemoryRankingStrategyKind.GraphBoosted
        };
        await policyStore.UpsertAsync(policy, cancellationToken: TestContext.Current.CancellationToken);
        var logger = new CapturingLogger<CompositeMemoryService>();
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            rankers: [ranker],
            logger: logger);

        await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(logger.Warnings, w => w.Contains("GraphBoosted") && w.Contains("ScoreMerge"));
    }

    [Fact]
    public async Task SearchAsync_WithRegisteredStrategy_DoesNotLogDegradationWarning()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var ranker = new StubRanker(MemoryRankingStrategyKind.ScoreMerge);
        var logger = new CapturingLogger<CompositeMemoryService>();
        var service = new CompositeMemoryService([fulltext], rankers: [ranker], logger: logger);

        await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(logger.Warnings);
    }

    [Fact]
    public async Task SearchAsync_WithConfigResolverBoundPolicy_ExcludesTiersNotInActiveTiers()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults = [Result("memory-2", "b", 0.95)]
        };
        var resolver = new StubMemoryConfigResolver
        {
            Config = new MemoryConfig { ActiveTiers = [MemoryTierKind.FullText] }
        };
        var service = new CompositeMemoryService(
            [fulltext, vector],
            configResolver: resolver);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal("memory-1", results[0].Id);
        Assert.Equal(0, vector.SearchCallCount);
    }

    [Fact]
    public async Task SearchAsync_WithConfigResolverListingVectorTier_QueriesVectorBackend()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5)]
        };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults = [Result("memory-2", "b", 0.95)]
        };
        var resolver = new StubMemoryConfigResolver
        {
            Config = new MemoryConfig
            {
                ActiveTiers = [MemoryTierKind.FullText, MemoryTierKind.Vector]
            }
        };
        var service = new CompositeMemoryService(
            [fulltext, vector],
            configResolver: resolver);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal("memory-2", results[0].Id);
        Assert.Equal(1, vector.SearchCallCount);
    }

    [Fact]
    public async Task SearchAsync_WithConfigResolverFinalTopK_CapsResults()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                Result("memory-1", "a", 0.9),
                Result("memory-2", "b", 0.8),
                Result("memory-3", "c", 0.7),
                Result("memory-4", "d", 0.6)
            ]
        };
        var resolver = new StubMemoryConfigResolver
        {
            Config = new MemoryConfig { FinalTopK = 2 }
        };
        var service = new CompositeMemoryService(
            [fulltext],
            configResolver: resolver);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.Equal(["memory-1", "memory-2"], results.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task SearchAsync_WhenOneBackendThrows_ReturnsResultsFromTheOthersAndLogsAWarning()
    {
        var fulltext = new RecordingMemoryBackend("fulltext") { SearchResults = [Result("m1", "x", 0.5)] };
        var vector = new FailingMemoryBackend("vector");
        var logger = new CapturingLogger<CompositeMemoryService>();
        var service = new CompositeMemoryService([fulltext, vector], logger: logger);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("m1", Assert.Single(results).Id);
        Assert.Contains(logger.Warnings, warning => warning.Contains("vector"));
    }

    [Fact]
    public async Task SearchAsync_WhenEveryBackendThrows_ReturnsEmpty()
    {
        var service = new CompositeMemoryService([new FailingMemoryBackend("fulltext"), new FailingMemoryBackend("vector")]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task SearchAsync_WhenAuditStoreThrows_StillReturnsResults()
    {
        var fulltext = new RecordingMemoryBackend("fulltext") { SearchResults = [Result("m1", "x", 0.5)] };
        var audit = new Mock<IMemoryAuditStore>();
        audit
            .Setup(a => a.RecordAsync(It.IsAny<MemoryAuditEntry>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("audit down"));
        var service = new CompositeMemoryService([fulltext], auditStore: audit.Object);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("m1", Assert.Single(results).Id);
    }

    [Fact]
    public async Task SearchAsync_WhenRerankerThrows_KeepsTheRankedOrder()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.5), Result("memory-2", "b", 0.4)]
        };
        var policyStore = new InMemoryMemoryRankingPolicyStore();
        await policyStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault("tenant-a") with { EnableCrossEncoderRerank = true },
            cancellationToken: TestContext.Current.CancellationToken);
        var service = new CompositeMemoryService(
            [fulltext],
            rankingPolicyStore: policyStore,
            reranker: new MemoryRerankerAdapter(new ThrowingMemoryReranker()));

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["memory-1", "memory-2"], results.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task SearchAsync_WithMinScore_DropsResultsBelowIt()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.9), Result("memory-2", "b", 0.5), Result("memory-3", "c", 0.49)]
        };
        var resolver = new StubMemoryConfigResolver { Config = new MemoryConfig { MinScore = 0.5 } };
        var service = new CompositeMemoryService([fulltext], configResolver: resolver);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["memory-1", "memory-2"], results.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task SearchAsync_WithoutMinScore_ReturnsAll()
    {
        var fulltext = new RecordingMemoryBackend("fulltext")
        {
            SearchResults = [Result("memory-1", "a", 0.9), Result("memory-2", "b", 0.01)]
        };
        var service = new CompositeMemoryService([fulltext], configResolver: new StubMemoryConfigResolver());

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task SearchAsync_ScoreMerge_AWeakFullTextHitDoesNotOutrankAStrongVectorHit()
    {
        var fulltext = new RecordingMemoryBackend("fulltext") { SearchResults = [Result("ft", "x", 0.08)] };
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage)
        {
            SearchResults = [Result("vec", "y", 0.9)]
        };
        var service = new CompositeMemoryService([fulltext, vector]);

        var results = await service.SearchAsync("tenant-a", "user-1", "query", limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["vec", "ft"], results.Select(r => r.Id).ToArray());
    }

    private static MemorySearchResult Result(string id, string content, double score)
        => new(id, content, score, "session-1", "preference", 4, "reason", DateTimeOffset.UtcNow);

    [Fact]
    public async Task SaveAsync_WithTheSameIdempotencyKey_ReturnsTheSameMemoryId()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var service = new CompositeMemoryService([backend]);

        var first = await service.SaveAsync("tenant-a", "user-1", Command() with { IdempotencyKey = "run-1:call-1" }, cancellationToken: TestContext.Current.CancellationToken);
        var retry = await service.SaveAsync("tenant-a", "user-1", Command() with { IdempotencyKey = "run-1:call-1" }, cancellationToken: TestContext.Current.CancellationToken);
        var other = await service.SaveAsync("tenant-a", "user-1", Command() with { IdempotencyKey = "run-1:call-2" }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, retry.Id);
        Assert.NotEqual(first.Id, other.Id);
        Assert.True(Guid.TryParse(first.Id, out _));
    }

    [Fact]
    public async Task SaveAsync_WithTheSameIdempotencyKeyForAnotherUserOrTenant_UsesAnotherId()
    {
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")]);
        var command = Command() with { IdempotencyKey = "run-1:call-1" };

        var user1 = await service.SaveAsync("tenant-a", "user-1", command, cancellationToken: TestContext.Current.CancellationToken);
        var user2 = await service.SaveAsync("tenant-a", "user-2", command, cancellationToken: TestContext.Current.CancellationToken);
        var tenantB = await service.SaveAsync("tenant-b", "user-1", command, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, new[] { user1.Id, user2.Id, tenantB.Id }.Distinct().Count());
    }

    [Fact]
    public async Task SaveAsync_WithoutAnIdempotencyKey_CreatesANewIdEachTime()
    {
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")]);

        var first = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        var second = await service.SaveAsync("tenant-a", "user-1", Command() with { IdempotencyKey = "  " }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task SaveAsync_SameContentForTheSameUser_ReturnsTheExistingMemory()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var first = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units.", IdempotencyKey = "run-1:call-1" },
            cancellationToken: TestContext.Current.CancellationToken);

        var second = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "  prefers METRIC units. ", IdempotencyKey = "run-2:call-9" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.SessionId, second.SessionId);
        var found = await service.SearchAsync("tenant-a", "user-1", "metric units", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(found);
    }

    [Fact]
    public async Task SaveAsync_SameContentInAnotherSession_ReturnsTheMemoryOfTheFirstSession()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var first = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units.", SessionId = "session-1" },
            cancellationToken: TestContext.Current.CancellationToken);

        var second = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units.", SessionId = "session-2" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("session-1", second.SessionId);
    }

    [Fact]
    public async Task SaveAsync_SameContentForAnotherUser_IsSaved()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var first = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units." },
            cancellationToken: TestContext.Current.CancellationToken);

        var second = await service.SaveAsync(
            "tenant-a", "user-2", Command() with { Content = "Prefers metric units." },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task SaveAsync_DifferentContentWithSharedWords_IsSaved()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var first = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units." },
            cancellationToken: TestContext.Current.CancellationToken);

        var second = await service.SaveAsync(
            "tenant-a", "user-1", Command() with { Content = "Prefers metric units for distances only." },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task SaveAsync_WhenTheDuplicateLookupFails_SavesNormally()
    {
        var failing = new Mock<IMemoryBackend>();
        failing.Setup(backend => backend.RequiredCategory).Returns((ModuleCategory?)null);
        failing.Setup(backend => backend.BackendName).Returns("failing");
        failing
            .Setup(backend => backend.SearchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("search is down"));
        var service = new CompositeMemoryService([failing.Object]);

        var saved = await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        failing.Verify(backend => backend.SaveAsync(It.Is<UserMemory>(memory => memory.Id == saved.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SaveAsync_WithoutAFullTextTier_SkipsTheDuplicateLookup()
    {
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var service = new CompositeMemoryService([vector]);

        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);
        await service.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, vector.SearchCallCount);
        Assert.Equal(2, vector.Saved.Count);
    }

    private static SaveMemoryCommand Command()
        => new(
            "Prefers concise answers.",
            Guid.NewGuid().ToString(),
            Guid.CreateVersion7().ToString(),
            "preference",
            4,
            "Useful in future conversations");
}

internal sealed class StubMemoryConfigResolver : IMemoryConfigResolver
{
    public MemoryConfig Config { get; init; } = MemoryConfig.CreateDefault();

    public ValueTask<MemoryConfig> ResolveAsync(
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Config);
}

internal sealed class StubRanker : IMemoryResultRanker
{
    public StubRanker(MemoryRankingStrategyKind strategy) => Strategy = strategy;

    public MemoryRankingStrategyKind Strategy { get; }

    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        var byId = new Dictionary<string, MemorySearchResult>();
        foreach (var (_, results) in resultsByBackend)
        {
            foreach (var result in results)
            {
                if (!byId.TryGetValue(result.Id, out var existing) || result.Score > existing.Score)
                {
                    byId[result.Id] = result;
                }
            }
        }

        return byId.Values
            .OrderByDescending(r => r.Score)
            .Take(policy.FinalTopK)
            .ToArray();
    }
}

internal sealed class QueryCapturingRanker(MemoryRankingStrategyKind strategy) : IQueryAwareMemoryResultRanker
{
    public MemoryRankingStrategyKind Strategy { get; } = strategy;
    public string? ReceivedQuery { get; private set; }

    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
        => throw new InvalidOperationException("RankAsync should have been preferred over Rank.");

    public Task<IReadOnlyList<MemorySearchResult>> RankAsync(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy,
        string query,
        CancellationToken cancellationToken = default)
    {
        ReceivedQuery = query;
        return Task.FromResult<IReadOnlyList<MemorySearchResult>>(
            resultsByBackend.Values.SelectMany(r => r).ToArray());
    }
}

/// <summary>
/// A minimal ranker registered under the GraphBoosted strategy that exercises
/// only the interface's cross-backend dedup contract (max score wins), without
/// any of the real GraphBoostedRanker's entity-extraction dependency.
/// </summary>
internal sealed class NoOpGraphBoostedStubRanker : IMemoryResultRanker
{
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.GraphBoosted;

    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        var byId = new Dictionary<string, MemorySearchResult>();
        foreach (var (_, results) in resultsByBackend)
        {
            foreach (var result in results)
            {
                if (!byId.TryGetValue(result.Id, out var existing) || result.Score > existing.Score)
                {
                    byId[result.Id] = result;
                }
            }
        }

        return byId.Values.OrderByDescending(r => r.Score).Take(policy.FinalTopK).ToArray();
    }
}

internal sealed class ReversingFakeReranker : IReranker
{
    public string Name => "reversing-fake";
    public bool Called { get; private set; }

    public Task<IReadOnlyList<RankedResult>> RerankAsync(
        string query,
        IReadOnlyList<RankedResult> candidates,
        CancellationToken cancellationToken = default)
    {
        Called = true;
        return Task.FromResult<IReadOnlyList<RankedResult>>(candidates.Reverse().ToArray());
    }
}

internal sealed class ThrowingMemoryReranker : IReranker
{
    public string Name => "throwing-fake";

    public Task<IReadOnlyList<RankedResult>> RerankAsync(
        string query,
        IReadOnlyList<RankedResult> candidates,
        CancellationToken cancellationToken = default)
        => throw new HttpRequestException("Simulated reranker failure.");
}

internal sealed class ConcurrencyProbe(int expectedParticipants)
{
    private readonly TaskCompletionSource<bool> _allEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;
    private int _current;
    private int _maxConcurrent;

    public int MaxConcurrent => _maxConcurrent;

    public async Task EnterAsync(CancellationToken cancellationToken)
    {
        var current = Interlocked.Increment(ref _current);
        InterlockedMax(current);

        try
        {
            if (Interlocked.Increment(ref _arrivals) == expectedParticipants)
                _allEntered.TrySetResult(true);

            await _allEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _current);
        }
    }

    private void InterlockedMax(int value)
    {
        int initial, computed;
        do
        {
            initial = _maxConcurrent;
            computed = Math.Max(initial, value);
        } while (Interlocked.CompareExchange(ref _maxConcurrent, computed, initial) != initial);
    }
}

internal sealed class ConcurrencyProbeMemoryBackend(
    string name,
    ConcurrencyProbe probe,
    IReadOnlyList<MemorySearchResult> searchResults) : IMemoryBackend
{
    public string BackendName => name;
    public ModuleCategory? RequiredCategory => null;

    public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId, int limit,
        CancellationToken cancellationToken = default)
    {
        await probe.EnterAsync(cancellationToken);
        return searchResults;
    }

    public Task<bool> DeleteAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => Task.FromResult(true);
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning)
        {
            Warnings.Add(formatter(state, exception));
        }
    }
}

internal sealed class FailingMemoryBackend(string name, ModuleCategory? requiredCategory = null) : IMemoryBackend
{
    public string BackendName => name;
    public ModuleCategory? RequiredCategory => requiredCategory;

    public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Simulated backend failure.");

    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId, int limit,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Simulated backend failure.");

    public Task<bool> DeleteAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => Task.FromResult(true);
}

internal sealed class RecordingMemoryBackend(string name, ModuleCategory? requiredCategory = null) : IMemoryBackend
{
    public string BackendName => name;
    public ModuleCategory? RequiredCategory => requiredCategory;
    public List<UserMemory> Saved { get; } = [];
    public List<string> DeletedIds { get; } = [];
    public IReadOnlyList<MemorySearchResult> SearchResults { get; init; } = [];
    public bool DeleteResult { get; init; } = true;
    public Exception? DeleteFailure { get; init; }
    public int SearchCallCount { get; private set; }

    public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        Saved.Add(memory);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId, int limit,
        CancellationToken cancellationToken = default)
    {
        SearchCallCount++;
        return Task.FromResult(SearchResults);
    }

    public Task<bool> DeleteAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
    {
        DeletedIds.Add(memoryId);
        if (DeleteFailure is not null)
        {
            throw DeleteFailure;
        }

        return Task.FromResult(DeleteResult);
    }
}
