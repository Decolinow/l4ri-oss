using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

public sealed class CompositeMemoryServiceGraphHookTests
{
    private static SaveMemoryCommand Command(string content = "Works at Acme Logistics.", IReadOnlyList<string>? tags = null)
        => new(content, "session-1", Guid.CreateVersion7().ToString(), "relationship", 3, "Useful")
        {
            Tags = tags
        };

    private sealed class RecordingHook : IMemoryGraphSaveHook
    {
        public List<(UserMemory Memory, string? AgentId, string? AgentName)> Calls { get; } = [];
        public bool Throw { get; set; }

        public Task OnMemorySavedAsync(UserMemory memory, string? agentId, string? agentName, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new InvalidOperationException("the queue is down");
            }

            Calls.Add((memory, agentId, agentName));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingErasure : IMemoryGraphErasure
    {
        public List<string> DeletedMemories { get; } = [];
        public List<string> DeletedUsers { get; } = [];
        public bool Throw { get; set; }

        public Task DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
        {
            if (Throw)
            {
                throw new InvalidOperationException("the graph store is down");
            }

            DeletedMemories.Add($"{tenantId}/{userId}/{memoryId}");
            return Task.CompletedTask;
        }

        public Task DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
        {
            DeletedUsers.Add($"{tenantId}/{userId}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRecall(bool enabled) : IMemoryGraphRecall
    {
        public bool Enabled { get; } = enabled;
        public double Boost => 0.1;
        public int MaxAdded => 2;
        public int Calls { get; private set; }
        public List<MemoryGraphRecallHit> Hits { get; } = [];
        public bool Throw { get; set; }

        public Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(
            string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
        {
            Calls++;
            if (Throw)
            {
                throw new InvalidOperationException("graph down");
            }

            return Task.FromResult<IReadOnlyList<MemoryGraphRecallHit>>(Hits);
        }
    }

    [Fact]
    public async Task Save_NormalisesTags_WritesThemToTheMemoryAndTheAuditEntry_AndSnapshotsTheAgentName()
    {
        var audit = new InMemoryMemoryAuditStore();
        var agentId = new AgentId(Guid.NewGuid());
        var registry = new Mock<IAgentRegistry>();
        registry.Setup(r => r.GetAsync(agentId, "t", null, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AgentDefinition?>(new AgentDefinition
            {
                Id = agentId, VersionId = new AgentVersionId(Guid.NewGuid()), Name = "Docs assistant", Description = "d", TenantId = "t"
            }));
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()], auditStore: audit, agentRegistry: registry.Object);

        var saved = await service.SaveAsync("t", "u", Command(tags: ["Billing", " Q4 Plan "]), agentId, TestContext.Current.CancellationToken);

        Assert.Equal(["billing", "q4-plan"], saved.Tags);
        var entry = Assert.Single(await audit.ListAsync("t", "u", 10, TestContext.Current.CancellationToken));
        Assert.Equal(["billing", "q4-plan"], entry.Tags);
        Assert.Equal("Docs assistant", entry.AgentName);
    }

    [Fact]
    public async Task Save_RejectsTooManyTags()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.SaveAsync("t", "u", Command(tags: Enumerable.Range(0, 9).Select(i => $"tag-{i}").ToArray()), null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Save_CallsTheGraphHookAfterTheAuditEntry_AndNeverFailsBecauseOfIt()
    {
        var hook = new RecordingHook();
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore(), graphSaveHook: hook);

        var saved = await service.SaveAsync("t", "u", Command(), null, TestContext.Current.CancellationToken);
        Assert.Equal(saved.Id, Assert.Single(hook.Calls).Memory.Id);

        hook.Throw = true;
        var second = await service.SaveAsync("t", "u", Command("Likes tea."), null, TestContext.Current.CancellationToken);
        Assert.NotNull(second);
        Assert.NotNull(await service.GetAsync("t", "u", second.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetAsync_ReadsOnlyTheOwnersMemory()
    {
        var service = new CompositeMemoryService([new InMemoryFullTextMemoryBackend()]);
        var saved = await service.SaveAsync("t", "u", Command(), null, TestContext.Current.CancellationToken);

        Assert.Equal(saved.Content, (await service.GetAsync("t", "u", saved.Id, TestContext.Current.CancellationToken))!.Content);
        Assert.Null(await service.GetAsync("t", "other-user", saved.Id, TestContext.Current.CancellationToken));
        Assert.Null(await service.GetAsync("other-tenant", "u", saved.Id, TestContext.Current.CancellationToken));
        Assert.Null(await service.GetAsync("t", "u", "missing", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_RemovesTheGraphDataOfTheMemory_AndAFailingGraphStoreKeepsTheMemoryLiveUntilARetry()
    {
        var erasure = new RecordingErasure();
        var service = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore(), graphErasure: erasure);
        var saved = await service.SaveAsync("t", "u", Command(), null, TestContext.Current.CancellationToken);

        Assert.True(await service.DeleteAsync("t", "u", saved.Id, TestContext.Current.CancellationToken));
        Assert.Equal([$"t/u/{saved.Id}"], erasure.DeletedMemories);

        erasure.Throw = true;
        var other = await service.SaveAsync("t", "u", Command("Another fact."), null, TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<MemoryEraseIncompleteException>(
            () => service.DeleteAsync("t", "u", other.Id, TestContext.Current.CancellationToken));
        Assert.Equal(["memory-graph"], error.FailedTiers);
        erasure.Throw = false;
        await service.DeleteAsync("t", "u", other.Id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DeleteAll_RemovesTheWholeGraphOfTheUser()
    {
        var erasure = new RecordingErasure();
        var service = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend()], auditStore: new InMemoryMemoryAuditStore(), graphErasure: erasure);
        await service.SaveAsync("t", "u", Command(), null, TestContext.Current.CancellationToken);
        await service.SaveAsync("t", "u", Command("Another fact."), null, TestContext.Current.CancellationToken);

        Assert.Equal(2, await service.DeleteAllForUserAsync("t", "u", TestContext.Current.CancellationToken));
        Assert.Equal(["t/u"], erasure.DeletedUsers);
    }

    [Fact]
    public async Task Recall_IsNeverCalled_WhenTheSwitchIsOff_AndTheResultIsTheSameAsWithoutTheService()
    {
        var recall = new FakeRecall(enabled: false);
        var backend = new InMemoryFullTextMemoryBackend();
        var withRecall = new CompositeMemoryService([backend], graphRecall: recall);
        var without = new CompositeMemoryService([backend]);
        await withRecall.SaveAsync("t", "u", Command("Works at Acme Logistics in Belo Horizonte."), null, TestContext.Current.CancellationToken);
        await withRecall.SaveAsync("t", "u", Command("Prefers dark mode at Acme."), null, TestContext.Current.CancellationToken);

        var a = await withRecall.SearchAsync("t", "u", "Acme", cancellationToken: TestContext.Current.CancellationToken);
        var b = await without.SearchAsync("t", "u", "Acme", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, recall.Calls);
        Assert.Equal(b.Select(r => (r.Id, r.Score)), a.Select(r => (r.Id, r.Score)));
    }

    [Fact]
    public async Task Recall_WhenOn_BoostsLinkedResultsAndAddsGraphFoundMemories()
    {
        var recall = new FakeRecall(enabled: true);
        var backend = new InMemoryFullTextMemoryBackend();
        var service = new CompositeMemoryService([backend], graphRecall: recall);
        var weak = await service.SaveAsync("t", "u", Command("Acme is a company. Dark mode and tea."), null, TestContext.Current.CancellationToken);
        var strong = await service.SaveAsync("t", "u", Command("Acme"), null, TestContext.Current.CancellationToken);
        var linked = await service.SaveAsync("t", "u", Command("Maria manages the Belo Horizonte office."), null, TestContext.Current.CancellationToken);
        recall.Hits.Add(new MemoryGraphRecallHit(weak.Id, 1.0, ["Acme"], false));
        recall.Hits.Add(new MemoryGraphRecallHit(linked.Id, 1.0, ["Maria"], true));

        var results = await service.SearchAsync("t", "u", "Acme", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, recall.Calls);
        Assert.Contains(results, r => r.Id == linked.Id);
        Assert.Contains(results, r => r.Id == strong.Id);
        var weakScore = results.Single(r => r.Id == weak.Id).Score;
        var baseline = await new CompositeMemoryService([backend]).SearchAsync("t", "u", "Acme", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(weakScore > baseline.Single(r => r.Id == weak.Id).Score);
        // The graph-found memory ranks below the results the search itself found.
        Assert.Equal(linked.Id, results[^1].Id);
    }

    [Fact]
    public async Task Recall_WhenOn_KeepsTheRankingWhenTheGraphFails()
    {
        var recall = new FakeRecall(enabled: true) { Throw = true };
        var backend = new InMemoryFullTextMemoryBackend();
        var service = new CompositeMemoryService([backend], graphRecall: recall);
        await service.SaveAsync("t", "u", Command("Acme"), null, TestContext.Current.CancellationToken);

        var results = await service.SearchAsync("t", "u", "Acme", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal(1, recall.Calls);
    }
}
