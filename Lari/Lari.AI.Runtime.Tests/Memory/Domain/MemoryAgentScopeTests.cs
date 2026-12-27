using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>A memory saved by an agent whose policy keeps memories private reaches that agent only, on every read path of the service.</summary>
public sealed class MemoryAgentScopeTests
{
    private const string Tenant = "tenant-a";
    private const string User = "user-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AgentId Private = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
    private static readonly AgentId Other = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    private static SaveMemoryCommand Command(string content)
        => new(content, "session-1", "run-1", "fact", 3, "useful");

    private sealed class Fixture
    {
        public InMemoryMemoryPolicyStore Policies { get; } = new();
        public InMemoryMemoryAuditStore Audit { get; } = new();
        public InMemoryFullTextMemoryBackend Backend { get; } = new();

        public CompositeMemoryService Service(
            IMemoryGraphRecall? recall = null, IEnumerable<IMemoryResultRanker>? rankers = null, IMemoryBackend? backend = null)
            => new([backend ?? Backend], Policies, Audit, graphRecall: recall, rankers: rankers);

        public async Task KeepPrivateAsync(AgentId agent)
            => await Policies.UpsertAsync(
                new MemoryGovernancePolicy(Tenant, agent, true, null, DateTimeOffset.UtcNow, "admin") { Scope = MemoryScope.Agent }, Ct);
    }

    private static async Task<(Fixture Fixture, UserMemory Memory)> SavedPrivatelyAsync(string content = "zephyr quartz")
    {
        var fixture = new Fixture();
        await fixture.KeepPrivateAsync(Private);
        var memory = await fixture.Service().SaveAsync(Tenant, User, Command(content), Private, Ct);
        return (fixture, memory);
    }

    [Fact]
    public async Task WithoutAScopeInThePolicy_AMemoryIsSharedAsBefore()
    {
        var fixture = new Fixture();
        var service = fixture.Service();

        var memory = await service.SaveAsync(Tenant, User, Command("zephyr quartz"), Private, Ct);

        Assert.Null(memory.AgentScope);
        Assert.Single(await service.SearchAsync(Tenant, User, "zephyr", agentId: Other, cancellationToken: Ct));
        Assert.Single(await service.SearchAsync(Tenant, User, "zephyr", cancellationToken: Ct));
    }

    [Fact]
    public async Task APrivateMemory_IsStampedAndAudited_AndOnlyItsAgentRecallsIt()
    {
        var (fixture, memory) = await SavedPrivatelyAsync();
        var service = fixture.Service();

        Assert.Equal(Private.Value.ToString(), memory.AgentScope);
        Assert.Equal(memory.AgentScope, (await fixture.Audit.GetWriteEntryAsync(Tenant, memory.Id, Ct))!.AgentScope);
        Assert.Single(await service.SearchAsync(Tenant, User, "zephyr", agentId: Private, cancellationToken: Ct));
        Assert.Empty(await service.SearchAsync(Tenant, User, "zephyr", agentId: Other, cancellationToken: Ct));
        Assert.Empty(await service.SearchAsync(Tenant, User, "zephyr", cancellationToken: Ct));
        // The owner still lists it.
        Assert.Single(await service.ListByUserAsync(Tenant, User, cancellationToken: Ct));
    }

    [Fact]
    public async Task MemoriesSavedBeforeThePolicy_StayShared()
    {
        var fixture = new Fixture();
        var service = fixture.Service();
        await service.SaveAsync(Tenant, User, Command("zephyr basalt"), Private, Ct);

        await fixture.KeepPrivateAsync(Private);

        Assert.Single(await service.SearchAsync(Tenant, User, "zephyr", agentId: Other, cancellationToken: Ct));
    }

    [Fact]
    public async Task TheSameFactSavedByAnotherAgent_DoesNotReturnThePrivateOne()
    {
        var (fixture, memory) = await SavedPrivatelyAsync();

        var shared = await fixture.Service().SaveAsync(Tenant, User, Command("zephyr quartz"), Other, Ct);

        Assert.NotEqual(memory.Id, shared.Id);
        Assert.Null(shared.AgentScope);
    }

    [Fact]
    public async Task AnotherAgent_CannotUpdateAPrivateMemory()
    {
        var (fixture, memory) = await SavedPrivatelyAsync();

        var updated = await fixture.Service().UpdateAsync(Tenant, User, memory.Id, new UpdateMemoryCommand("changed"), Other, Ct);

        Assert.Null(updated);
        Assert.Equal("zephyr quartz", (await fixture.Backend.GetAsync(Tenant, User, memory.Id, Ct))!.Content);
    }

    [Fact]
    public async Task ABackendThatDoesNotApplyTheScope_IsNeverGivenAPrivateMemory()
    {
        var fixture = new Fixture();
        await fixture.KeepPrivateAsync(Private);
        var backend = new ScopeBlindBackend();

        var error = await Assert.ThrowsAsync<LariException>(
            () => fixture.Service(backend: backend).SaveAsync(Tenant, User, Command("zephyr quartz"), Private, Ct));

        Assert.Equal(LariErrorCategory.PolicyDenied, error.Category);
        Assert.Empty(backend.Saved);
    }

    [Fact]
    public async Task TheGraphRecall_DoesNotAddAPrivateMemoryForAnotherAgent()
    {
        var (fixture, memory) = await SavedPrivatelyAsync();
        var service = fixture.Service(new Recall(memory.Id));

        Assert.Empty(await service.SearchAsync(Tenant, User, "unrelated", agentId: Other, cancellationToken: Ct));
        Assert.Empty(await service.SearchAsync(Tenant, User, "unrelated", cancellationToken: Ct));
        Assert.Single(await service.SearchAsync(Tenant, User, "unrelated", agentId: Private, cancellationToken: Ct));
    }

    [Fact]
    public async Task ARankerCannotBringInAResultTheTiersDidNotReturn()
    {
        var (fixture, memory) = await SavedPrivatelyAsync();
        // Stands for a remote worker that answers with a memory it was never sent.
        var ranker = new InjectingRanker(new MemorySearchResult(memory.Id, memory.Content, 1, "session-1", "fact", 3, "useful", memory.CreatedAt));
        var service = fixture.Service(rankers: [ranker]);

        Assert.Empty(await service.SearchAsync(Tenant, User, "zephyr", agentId: Other, cancellationToken: Ct));
        // Nothing private was sent out to it either.
        Assert.Empty(ranker.Received);
    }

    [Fact]
    public async Task TheRecalledBlock_CarriesTheScope_AndAnotherAgentGetsNone()
    {
        var (fixture, _) = await SavedPrivatelyAsync();
        var injector = new MemoryContextInjector(fixture.Service(), rankingPolicyStore: new AutoInject());

        Assert.Null(await injector.BuildMemoryContextAsync(Tenant, User, "zephyr", "session-1", Other, Ct));
        var block = await injector.BuildMemoryContextAsync(Tenant, User, "zephyr", "session-1", Private, Ct);

        Assert.Equal(
            Private.Value.ToString(),
            block!.AdditionalProperties![Lari.AI.Core.Conversations.Domain.ChatMessageKinds.MemoryScopeKey]);
    }

    private sealed class Recall(string memoryId) : IMemoryGraphRecall
    {
        public bool Enabled => true;
        public double Boost => 0.1;
        public int MaxAdded => 2;

        public Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(
            string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<MemoryGraphRecallHit>>([new MemoryGraphRecallHit(memoryId, 1, [], false)]);
    }

    private sealed class InjectingRanker(MemorySearchResult injected) : IMemoryResultRanker
    {
        public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.ScoreMerge;
        public List<MemorySearchResult> Received { get; } = [];

        public IReadOnlyList<MemorySearchResult> Rank(
            IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend, MemoryRankingPolicy policy)
        {
            Received.AddRange(resultsByBackend.Values.SelectMany(results => results));
            return [injected];
        }
    }

    private sealed class AutoInject : IMemoryRankingPolicyStore
    {
        public Task<MemoryRankingPolicy> GetAsync(string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
            => Task.FromResult(MemoryRankingPolicy.CreateDefault(tenantId) with { AutoInjectIntoContext = true });

        public Task DeleteAsync(string tenantId, AgentId agentId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpsertAsync(MemoryRankingPolicy policy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class ScopeBlindBackend : IMemoryBackend
    {
        public List<UserMemory> Saved { get; } = [];
        public string BackendName => "blind";
        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
        {
            Saved.Add(memory);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }
}
