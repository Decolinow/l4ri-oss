using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// Erase order: every tier is erased first, the audit entry is marked deleted only when every tier confirmed, a failed tier is named
/// (never the content) and a retry is idempotent.
/// </summary>
public sealed class MemoryEraseOrderTests
{
    private const string Secret = "The passport number is hidden-in-this-content.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SaveMemoryCommand Command(string content = Secret)
        => new(content, "session-1", Guid.CreateVersion7().ToString(), "fact", 3, "Useful");

    private sealed class Tier(string name, ModuleCategory? category = null) : IMemoryBackend
    {
        private readonly HashSet<string> _held = [];

        public string BackendName => name;
        public ModuleCategory? RequiredCategory => category;
        public bool FailDeletes { get; set; }
        public bool Holds(string id) => _held.Contains(id);

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        {
            _held.Add(memory.Id);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        {
            if (FailDeletes)
            {
                throw new InvalidOperationException("tier down");
            }

            return Task.FromResult(_held.Remove(memoryId));
        }

        public Task<UserMemory?> GetAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult<UserMemory?>(null);

        public Task<bool?> ExistsAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult<bool?>(_held.Contains(memoryId));
    }

    private sealed class Graph : IMemoryGraphErasure
    {
        public bool Fail { get; set; }
        public int MemoryCalls { get; private set; }
        public int UserCalls { get; private set; }

        public Task DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
        {
            MemoryCalls++;
            return Fail ? throw new InvalidOperationException("graph down") : Task.CompletedTask;
        }

        public Task DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
        {
            UserCalls++;
            return Fail ? throw new InvalidOperationException("graph down") : Task.CompletedTask;
        }
    }

    private static async Task<bool> IsLiveAsync(IMemoryAuditStore audit, string memoryId)
        => (await audit.ListAsync("t", "u", 50, Ct)).Any(e => e.Action == MemoryAuditAction.Write && e.MemoryId == memoryId && e.DeletedAt is null);

    [Fact]
    public async Task APartialFailure_ErasesTheOtherTiers_KeepsTheEntryLive_AndNamesTheTierNotTheContent()
    {
        var fulltext = new Tier("fulltext");
        var vector = new Tier("vector", ModuleCategory.VectorStorage);
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([vector, fulltext], auditStore: audit);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);
        vector.FailDeletes = true;

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAsync("t", "u", saved.Id, Ct));

        Assert.Equal(["vector"], error.FailedTiers);
        Assert.DoesNotContain("passport", error.Message);
        Assert.False(fulltext.Holds(saved.Id));
        Assert.True(await IsLiveAsync(audit, saved.Id));
    }

    [Fact]
    public async Task ARetryAfterAPartialFailure_CompletesAndMarksTheEntryDeleted()
    {
        var fulltext = new Tier("fulltext");
        var vector = new Tier("vector", ModuleCategory.VectorStorage);
        var graph = new Graph();
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([fulltext, vector], auditStore: audit, graphErasure: graph);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);
        vector.FailDeletes = true;
        await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAsync("t", "u", saved.Id, Ct));

        vector.FailDeletes = false;
        await service.DeleteAsync("t", "u", saved.Id, Ct);

        Assert.False(vector.Holds(saved.Id));
        Assert.False(await IsLiveAsync(audit, saved.Id));
        Assert.Empty(await service.ListByUserAsync("t", "u", cancellationToken: Ct));

        // A second retry changes nothing and does not fail.
        await service.DeleteAsync("t", "u", saved.Id, Ct);
    }

    [Fact]
    public async Task AFailingFirstTier_DoesNotStopTheLaterTiersOrTheGraph()
    {
        var fulltext = new Tier("fulltext") { FailDeletes = true };
        var vector = new Tier("vector", ModuleCategory.VectorStorage);
        var graph = new Graph();
        var service = new CompositeMemoryService([fulltext, vector], auditStore: new InMemoryMemoryAuditStore(), graphErasure: graph);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAsync("t", "u", saved.Id, Ct));

        Assert.Equal(["fulltext"], error.FailedTiers);
        Assert.False(vector.Holds(saved.Id));
        Assert.Equal(1, graph.MemoryCalls);
    }

    [Fact]
    public async Task AFailingGraph_KeepsTheEntryLive_UntilTheRetry()
    {
        var graph = new Graph { Fail = true };
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new Tier("fulltext")], auditStore: audit, graphErasure: graph);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAsync("t", "u", saved.Id, Ct));
        Assert.Equal(["memory-graph"], error.FailedTiers);
        Assert.True(await IsLiveAsync(audit, saved.Id));

        graph.Fail = false;
        await service.DeleteAsync("t", "u", saved.Id, Ct);
        Assert.False(await IsLiveAsync(audit, saved.Id));
    }

    [Fact]
    public async Task AFailingJobStore_IsNamedAndTheTiersAreStillErased()
    {
        var fulltext = new Tier("fulltext");
        var jobs = new Mock<IMemoryVectorJobStore>();
        jobs.Setup(s => s.DeleteForMemoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Throws(new InvalidOperationException("job store down"));
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([fulltext], auditStore: audit, vectorJobStore: jobs.Object);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAsync("t", "u", saved.Id, Ct));

        Assert.Equal(["vector-jobs"], error.FailedTiers);
        Assert.False(fulltext.Holds(saved.Id));
        Assert.True(await IsLiveAsync(audit, saved.Id));
    }

    [Fact]
    public async Task AMemoryThatNeverReachedTheVectorTier_IsErasedAndTheEntryIsMarkedDeleted()
    {
        var fulltext = new Tier("fulltext");
        var vector = new Tier("vector", ModuleCategory.VectorStorage);
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([fulltext, vector], auditStore: audit);
        var saved = await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);
        await vector.DeleteAsync("t", "u", saved.Id, Ct); // The vector write was queued and never landed: the tier does not hold the memory.

        await service.DeleteAsync("t", "u", saved.Id, Ct);

        Assert.False(await IsLiveAsync(audit, saved.Id));
    }

    [Fact]
    public async Task DeleteAllForUser_ErasesTheOtherMemories_ThenNamesTheTiersAndRedactsNothingUntilTheRetry()
    {
        var fulltext = new Tier("fulltext");
        var vector = new Tier("vector", ModuleCategory.VectorStorage);
        var graph = new Graph();
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([fulltext, vector], auditStore: audit, graphErasure: graph);
        var first = await service.SaveAsync("t", "u", Command("First fact."), cancellationToken: Ct);
        var second = await service.SaveAsync("t", "u", Command("Second fact."), cancellationToken: Ct);
        await service.SearchAsync("t", "u", "where is my passport", limit: 3, cancellationToken: Ct);
        vector.FailDeletes = true;

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAllForUserAsync("t", "u", Ct));

        Assert.Equal(["vector"], error.FailedTiers);
        Assert.Equal(2, error.FailedMemories);
        Assert.False(fulltext.Holds(first.Id));
        Assert.False(fulltext.Holds(second.Id));
        Assert.True(await IsLiveAsync(audit, first.Id));
        Assert.True(await IsLiveAsync(audit, second.Id));
        Assert.Contains(await audit.ListAsync("t", "u", 50, Ct), e => e.Action == MemoryAuditAction.Search && e.Detail == MemoryAuditEntry.DescribeSearchQuery("where is my passport"));

        vector.FailDeletes = false;
        Assert.Equal(2, await service.DeleteAllForUserAsync("t", "u", Ct));

        Assert.Empty(await service.ListByUserAsync("t", "u", cancellationToken: Ct));
        Assert.DoesNotContain(await audit.ListAsync("t", "u", 50, Ct), e => e.Action == MemoryAuditAction.Search && e.Detail != MemoryAuditEntry.RedactedSearchDetail);
    }

    [Fact]
    public async Task DeleteAllForUser_WithAFailingGraph_NamesItAndTheRetryRunsTheUserEraseAgain()
    {
        var graph = new Graph { Fail = true };
        var service = new CompositeMemoryService([new Tier("fulltext")], auditStore: new InMemoryMemoryAuditStore(), graphErasure: graph);
        await service.SaveAsync("t", "u", Command(), cancellationToken: Ct);

        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(() => service.DeleteAllForUserAsync("t", "u", Ct));
        Assert.Contains("memory-graph", error.FailedTiers);

        graph.Fail = false;
        await service.DeleteAllForUserAsync("t", "u", Ct);
        Assert.True(graph.UserCalls >= 2);
    }
}
