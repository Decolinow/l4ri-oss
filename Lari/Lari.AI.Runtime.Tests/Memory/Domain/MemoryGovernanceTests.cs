using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Retention;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class MemoryGovernanceTests
{
    [Fact]
    public async Task SaveAsync_WhenTenantPolicyIsDisabled_ThrowsPolicyDenied()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: false, null, DateTimeOffset.UtcNow, "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var memory = new CompositeMemoryService([backend], policyStore);

        var exception = await Assert.ThrowsAsync<LariException>(
            () => memory.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.PolicyDenied, exception.Category);
        Assert.Empty(backend.Saved);
    }

    [Fact]
    public async Task SearchAsync_WhenTenantPolicyIsDisabled_ThrowsPolicyDenied()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: false, null, DateTimeOffset.UtcNow, "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var memory = new CompositeMemoryService([backend], policyStore);

        var exception = await Assert.ThrowsAsync<LariException>(
            () => memory.SearchAsync("tenant-a", "user-1", "query", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.PolicyDenied, exception.Category);
    }

    [Fact]
    public async Task SaveAsync_WithNoPolicyStoreConfigured_StaysEnabledForBackwardCompatibility()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var memory = new CompositeMemoryService([backend]);

        await memory.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(backend.Saved);
    }

    [Fact]
    public async Task SaveAsync_WhenAgentPolicyIsDisabled_ThrowsPolicyDenied()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var policyStore = new InMemoryMemoryPolicyStore();
        var agentId = AgentId.Create();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy(
                "tenant-a", agentId, IsEnabled: false, RetentionPeriod: null, DateTimeOffset.UtcNow, "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var memory = new CompositeMemoryService([backend], policyStore);

        var exception = await Assert.ThrowsAsync<LariException>(
            () => memory.SaveAsync("tenant-a", "user-1", Command(), agentId, TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.PolicyDenied, exception.Category);
        Assert.Empty(backend.Saved);
    }

    [Fact]
    public async Task SaveAsync_WhenAgentPolicyMissing_FallsBackToTenantPolicy()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy(
                "tenant-a", AgentId: null, IsEnabled: false, RetentionPeriod: null, DateTimeOffset.UtcNow, "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var memory = new CompositeMemoryService([backend], policyStore);

        var exception = await Assert.ThrowsAsync<LariException>(
            () => memory.SaveAsync(
                "tenant-a", "user-1", Command(), AgentId.Create(), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.PolicyDenied, exception.Category);
    }

    [Fact]
    public async Task SaveAsync_RecordsAWriteAuditEntry()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var auditStore = new InMemoryMemoryAuditStore();
        var memory = new CompositeMemoryService([backend], auditStore: auditStore);

        var saved = await memory.SaveAsync(
            "tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        var entries = await auditStore.ListAsync("tenant-a", "user-1", 10, cancellationToken: TestContext.Current.CancellationToken);
        var entry = Assert.Single(entries);
        Assert.Equal(MemoryAuditAction.Write, entry.Action);
        Assert.Equal(saved.Id, entry.MemoryId);
        Assert.Null(entry.DeletedAt);
    }

    [Fact]
    public async Task SearchAsync_RecordsASearchAuditEntry()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var auditStore = new InMemoryMemoryAuditStore();
        var memory = new CompositeMemoryService([backend], auditStore: auditStore);

        await memory.SearchAsync("tenant-a", "user-1", "coding preferences", cancellationToken: TestContext.Current.CancellationToken);

        var entries = await auditStore.ListAsync("tenant-a", "user-1", 10, cancellationToken: TestContext.Current.CancellationToken);
        var entry = Assert.Single(entries);
        Assert.Equal(MemoryAuditAction.Search, entry.Action);
        Assert.Equal(MemoryAuditEntry.DescribeSearchQuery("coding preferences"), entry.Detail);
    }

    [Fact]
    public async Task SearchAsync_RecordsExactlyOneAuditEntryRegardlessOfBackendCount()
    {
        var fulltext = new RecordingMemoryBackend("fulltext");
        var vector = new RecordingMemoryBackend("vector", ModuleCategory.VectorStorage);
        var auditStore = new InMemoryMemoryAuditStore();
        var memory = new CompositeMemoryService([fulltext, vector], auditStore: auditStore);

        await memory.SearchAsync("tenant-a", "user-1", "coding preferences", cancellationToken: TestContext.Current.CancellationToken);

        var entries = await auditStore.ListAsync("tenant-a", "user-1", 10, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(entries);
    }

    [Fact]
    public async Task SearchAsync_RecordsResolvedStrategyAndScoresInAuditEntry()
    {
        var backend = new RecordingMemoryBackend("fulltext")
        {
            SearchResults =
            [
                new MemorySearchResult("mem-1", "content", 0.85, "session", "category", 3, "reason", DateTimeOffset.UtcNow)
            ]
        };
        var auditStore = new InMemoryMemoryAuditStore();
        var memory = new CompositeMemoryService([backend], auditStore: auditStore);

        await memory.SearchAsync("tenant-a", "user-1", "coding preferences", cancellationToken: TestContext.Current.CancellationToken);

        var entries = await auditStore.ListAsync("tenant-a", "user-1", 10, cancellationToken: TestContext.Current.CancellationToken);
        var entry = Assert.Single(entries);
        Assert.Equal("ScoreMerge", entry.ResolvedStrategy);
        Assert.NotNull(entry.FusedScore);
        Assert.Equal(0.85, entry.FusedScore);
        Assert.Equal(0.85, entry.FinalScore);
        Assert.Equal(1, entry.ReturnedCount);
        var perBackend = Assert.Single(entry.PerBackendScores!);
        Assert.Equal("fulltext", perBackend.Key);
        Assert.Equal(0.85, perBackend.Value);
    }

    [Fact]
    public async Task DeleteAsync_DeletesFromEveryActiveBackendAndMarksAuditEntryDeleted()
    {
        var backend = new RecordingMemoryBackend("fulltext");
        var auditStore = new InMemoryMemoryAuditStore();
        var memory = new CompositeMemoryService([backend], auditStore: auditStore);
        var saved = await memory.SaveAsync("tenant-a", "user-1", Command(), cancellationToken: TestContext.Current.CancellationToken);

        var deleted = await memory.DeleteAsync("tenant-a", "user-1", saved.Id, TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Contains(saved.Id, backend.DeletedIds);
        var expired = await auditStore.ListExpiredWritesAsync("tenant-a", DateTimeOffset.MaxValue, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(expired);
        var entries = await auditStore.ListAsync("tenant-a", "user-1", 10, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(entries, entry => entry.Action == MemoryAuditAction.Delete && entry.MemoryId == saved.Id);
    }

    [Fact]
    public async Task SweepExpiredMemoriesAsync_ContinuesAfterAFailingDelete()
    {
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy(
                "tenant-a",
                AgentId: null,
                IsEnabled: true,
                RetentionPeriod: TimeSpan.FromDays(7),
                DateTimeOffset.UtcNow,
                "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var auditStore = new InMemoryMemoryAuditStore();
        foreach (var memoryId in new[] { "bad-memory", "old-memory" })
        {
            await auditStore.RecordAsync(new MemoryAuditEntry(
                Guid.NewGuid(),
                "tenant-a",
                "user-1",
                MemoryAuditAction.Write,
                "expired",
                DateTimeOffset.UtcNow - TimeSpan.FromDays(10))
            {
                MemoryId = memoryId
            }, cancellationToken: TestContext.Current.CancellationToken);
        }

        var memoryService = new Mock<IMemoryService>();
        memoryService
            .Setup(service => service.DeleteAsync("tenant-a", "user-1", "bad-memory", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Memory deletion did not complete on every backend."));
        var sweep = new MemoryRetentionSweepService(
            policyStore,
            auditStore,
            memoryService.Object,
            NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "old-memory", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SweepExpiredMemoriesAsync_DeletesWritesOlderThanRetentionAndLeavesFreshOnes()
    {
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy(
                "tenant-a",
                AgentId: null,
                IsEnabled: true,
                RetentionPeriod: TimeSpan.FromDays(7),
                DateTimeOffset.UtcNow,
                "admin-1"), cancellationToken: TestContext.Current.CancellationToken);
        var auditStore = new InMemoryMemoryAuditStore();
        await auditStore.RecordAsync(new MemoryAuditEntry(
            Guid.NewGuid(),
            "tenant-a",
            "user-1",
            MemoryAuditAction.Write,
            "old memory",
            DateTimeOffset.UtcNow - TimeSpan.FromDays(10))
        {
            MemoryId = "old-memory"
        }, cancellationToken: TestContext.Current.CancellationToken);
        await auditStore.RecordAsync(new MemoryAuditEntry(
            Guid.NewGuid(),
            "tenant-a",
            "user-1",
            MemoryAuditAction.Write,
            "fresh memory",
            DateTimeOffset.UtcNow - TimeSpan.FromHours(1))
        {
            MemoryId = "fresh-memory"
        }, cancellationToken: TestContext.Current.CancellationToken);
        var memoryService = new Mock<IMemoryService>();
        var sweep = new MemoryRetentionSweepService(
            policyStore,
            auditStore,
            memoryService.Object,
            NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "old-memory", It.IsAny<CancellationToken>()),
            Times.Once);
        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "fresh-memory", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Sweep_WithAnEmptyAuditStore_StillDeletesExpiredMemoriesFromAnExpirableBackend()
    {
        var policyStore = await PolicyStoreWithRetentionAsync(TimeSpan.FromDays(7));
        var backend = new ExpirableMemoryBackend([new ExpiredMemoryRef("tenant-a", "user-1", "old-memory")]);
        var memoryService = new Mock<IMemoryService>();
        var sweep = new MemoryRetentionSweepService(
            policyStore,
            new InMemoryMemoryAuditStore(),
            memoryService.Object,
            NullLogger<MemoryRetentionSweepService>.Instance,
            backends: [backend]);

        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "old-memory", It.IsAny<CancellationToken>()),
            Times.Once);
        var cutoff = Assert.Single(backend.Cutoffs);
        Assert.InRange(DateTimeOffset.UtcNow - cutoff, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Sweep_WithAnExpirableBackend_PagesUntilTheBackendHasNothingLeft()
    {
        var policyStore = await PolicyStoreWithRetentionAsync(TimeSpan.FromDays(7));
        var refs = Enumerable.Range(0, 1200).Select(i => new ExpiredMemoryRef("tenant-a", "user-1", $"m{i}")).ToArray();
        var backend = new ExpirableMemoryBackend(refs);
        var memoryService = new Mock<IMemoryService>();
        memoryService
            .Setup(service => service.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((_, _, id, _) => backend.Remove(id))
            .ReturnsAsync(true);
        var sweep = new MemoryRetentionSweepService(
            policyStore,
            new InMemoryMemoryAuditStore(),
            memoryService.Object,
            NullLogger<MemoryRetentionSweepService>.Instance,
            backends: [backend]);

        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(1200));
        Assert.All(backend.Limits, limit => Assert.Equal(500, limit));
    }

    [Fact]
    public async Task Sweep_WithAFailingDelete_LogsAndDoesNotLoopForever()
    {
        var policyStore = await PolicyStoreWithRetentionAsync(TimeSpan.FromDays(7));
        var backend = new ExpirableMemoryBackend(
            [new ExpiredMemoryRef("tenant-a", "user-1", "bad"), new ExpiredMemoryRef("tenant-a", "user-1", "good")]);
        var memoryService = new Mock<IMemoryService>();
        memoryService
            .Setup(service => service.DeleteAsync("tenant-a", "user-1", "bad", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("backend down"));
        memoryService
            .Setup(service => service.DeleteAsync("tenant-a", "user-1", "good", It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((_, _, id, _) => backend.Remove(id))
            .ReturnsAsync(true);
        var sweep = new MemoryRetentionSweepService(
            policyStore,
            new InMemoryMemoryAuditStore(),
            memoryService.Object,
            NullLogger<MemoryRetentionSweepService>.Instance,
            backends: [backend]);

        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "good", It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.True(backend.Limits.Count <= 3);
    }

    [Fact]
    public async Task Sweep_ResolvedFromTheContainer_ReceivesTheRegisteredBackends()
    {
        var policyStore = await PolicyStoreWithRetentionAsync(TimeSpan.FromDays(7));
        var backend = new ExpirableMemoryBackend([new ExpiredMemoryRef("tenant-a", "user-1", "old-memory")]);
        var memoryService = new Mock<IMemoryService>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMemoryPolicyStore>(policyStore);
        services.AddSingleton<IMemoryAuditStore>(new InMemoryMemoryAuditStore());
        services.AddSingleton(memoryService.Object);
        services.AddSingleton<IMemoryBackend>(backend);
        services.AddSingleton<IHostedService, MemoryRetentionSweepService>();
        using var provider = services.BuildServiceProvider();

        var sweep = Assert.IsType<MemoryRetentionSweepService>(
            Assert.Single(provider.GetServices<IHostedService>()));
        await sweep.SweepExpiredMemoriesAsync(cancellationToken: TestContext.Current.CancellationToken);

        memoryService.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "old-memory", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Sweep_WithAnOutOfRangeRetentionInOneTenant_StillSweepsTheOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: true, RetentionPeriod: TimeSpan.FromDays(1_000_000), DateTimeOffset.UtcNow, "admin-a"), ct);
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy("tenant-b", AgentId: null, IsEnabled: true, RetentionPeriod: TimeSpan.FromDays(1), DateTimeOffset.UtcNow, "admin-b"), ct);
        var auditStore = new InMemoryMemoryAuditStore();
        foreach (var tenantId in new[] { "tenant-a", "tenant-b" })
        {
            await auditStore.RecordAsync(new MemoryAuditEntry(
                Guid.NewGuid(), tenantId, "user-1", MemoryAuditAction.Write, "memory", DateTimeOffset.UtcNow - TimeSpan.FromDays(10))
            {
                MemoryId = tenantId + "-memory"
            }, ct);
        }

        var memoryService = new Mock<IMemoryService>();
        var sweep = new MemoryRetentionSweepService(
            policyStore, auditStore, memoryService.Object, NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(ct);

        memoryService.Verify(service => service.DeleteAsync("tenant-b", "user-1", "tenant-b-memory", It.IsAny<CancellationToken>()), Times.Once);
        memoryService.Verify(service => service.DeleteAsync("tenant-a", "user-1", "tenant-a-memory", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Sweep_WhenTheStoreFailsForOneTenant_StillSweepsTheOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var policies = new[] { "tenant-a", "tenant-b" }
            .Select(tenantId => new MemoryGovernancePolicy(tenantId, AgentId: null, IsEnabled: true, RetentionPeriod: TimeSpan.FromDays(1), DateTimeOffset.UtcNow, "admin"))
            .ToArray();
        var policyStore = new Mock<IMemoryPolicyStore>();
        policyStore.Setup(store => store.ListWithRetentionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(policies);
        policyStore.Setup(store => store.GetAsync("tenant-a", It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The policy of this tenant cannot be read."));
        policyStore.Setup(store => store.GetAsync("tenant-b", It.IsAny<AgentId?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(policies[1]);
        var auditStore = new InMemoryMemoryAuditStore();
        foreach (var tenantId in new[] { "tenant-a", "tenant-b" })
        {
            await auditStore.RecordAsync(new MemoryAuditEntry(
                Guid.NewGuid(), tenantId, "user-1", MemoryAuditAction.Write, "memory", DateTimeOffset.UtcNow - TimeSpan.FromDays(10))
            {
                MemoryId = tenantId + "-memory"
            }, ct);
        }

        var memoryService = new Mock<IMemoryService>();
        var sweep = new MemoryRetentionSweepService(
            policyStore.Object, auditStore, memoryService.Object, NullLogger<MemoryRetentionSweepService>.Instance);

        await sweep.SweepExpiredMemoriesAsync(ct);

        memoryService.Verify(service => service.DeleteAsync("tenant-b", "user-1", "tenant-b-memory", It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task<InMemoryMemoryPolicyStore> PolicyStoreWithRetentionAsync(TimeSpan retention)
    {
        var policyStore = new InMemoryMemoryPolicyStore();
        await policyStore.UpsertAsync(
            new MemoryGovernancePolicy("tenant-a", AgentId: null, IsEnabled: true, RetentionPeriod: retention, DateTimeOffset.UtcNow, "admin-1"),
            cancellationToken: TestContext.Current.CancellationToken);
        return policyStore;
    }

    private sealed class ExpirableMemoryBackend(IEnumerable<ExpiredMemoryRef> expired) : IMemoryBackend, IExpirableMemoryBackend
    {
        private readonly List<ExpiredMemoryRef> _expired = expired.ToList();

        public List<DateTimeOffset> Cutoffs { get; } = [];
        public List<int> Limits { get; } = [];
        public string BackendName => "expirable";
        public ModuleCategory? RequiredCategory => null;

        public void Remove(string memoryId) => _expired.RemoveAll(entry => entry.MemoryId == memoryId);

        public Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(
            string tenantId, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
        {
            Cutoffs.Add(olderThan);
            Limits.Add(limit);
            return Task.FromResult<IReadOnlyList<ExpiredMemoryRef>>(
                _expired.Where(entry => entry.TenantId == tenantId).Take(limit).ToArray());
        }

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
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
