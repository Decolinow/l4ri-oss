using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Retention;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// A memory is governed by the policy of the agent that wrote it; an agent policy replaces the tenant policy
/// for that agent's memories (null retention means never expire) and a memory with an unknown writer follows the tenant policy.
/// </summary>
public sealed class MemoryRetentionAgentPolicyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly AgentId AgentA = AgentId.Create();
    private static readonly AgentId AgentB = AgentId.Create();

    private sealed class Fixture
    {
        public InMemoryMemoryPolicyStore Policies { get; } = new();
        public InMemoryMemoryAuditStore Audit { get; } = new();
        public Mock<IMemoryService> Memory { get; } = new();

        public async Task PolicyAsync(string tenant, AgentId? agent, TimeSpan? retention)
            => await Policies.UpsertAsync(
                new MemoryGovernancePolicy(tenant, agent, IsEnabled: true, retention, DateTimeOffset.UtcNow, "admin-1"), Ct);

        public async Task WriteAsync(string tenant, string memoryId, TimeSpan age, AgentId? agent, string user = "user-1")
            => await Audit.RecordAsync(
                new MemoryAuditEntry(Guid.NewGuid(), tenant, user, MemoryAuditAction.Write, "text", DateTimeOffset.UtcNow - age)
                {
                    MemoryId = memoryId,
                    AgentId = agent
                },
                Ct);

        public MemoryRetentionSweepService Sweep(params IMemoryBackend[] backends)
            => new(Policies, Audit, Memory.Object, NullLogger<MemoryRetentionSweepService>.Instance, backends: backends);

        public void VerifyDeleted(string tenant, string memoryId, string user = "user-1")
            => Memory.Verify(service => service.DeleteAsync(tenant, user, memoryId, It.IsAny<CancellationToken>()), Times.Once);

        public void VerifyKept(string tenant, string memoryId, string user = "user-1")
            => Memory.Verify(service => service.DeleteAsync(tenant, user, memoryId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AgentPolicyWithoutTenantRetention_DeletesOnlyThatAgentsExpiredMemories()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(7));
        await fixture.WriteAsync("tenant-a", "by-a", TimeSpan.FromDays(8), AgentA);
        await fixture.WriteAsync("tenant-a", "by-b", TimeSpan.FromDays(8), AgentB);
        await fixture.WriteAsync("tenant-a", "by-nobody", TimeSpan.FromDays(8), agent: null);

        await fixture.Sweep().SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyDeleted("tenant-a", "by-a");
        fixture.VerifyKept("tenant-a", "by-b");
        fixture.VerifyKept("tenant-a", "by-nobody");
    }

    [Fact]
    public async Task AgentPolicyShorterThanTheTenantPolicy_ReplacesItForThatAgentOnly()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", agent: null, TimeSpan.FromDays(30));
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(7));
        await fixture.WriteAsync("tenant-a", "a-10d", TimeSpan.FromDays(10), AgentA);
        await fixture.WriteAsync("tenant-a", "b-10d", TimeSpan.FromDays(10), AgentB);
        await fixture.WriteAsync("tenant-a", "none-10d", TimeSpan.FromDays(10), agent: null);
        await fixture.WriteAsync("tenant-a", "b-31d", TimeSpan.FromDays(31), AgentB);
        await fixture.WriteAsync("tenant-a", "none-31d", TimeSpan.FromDays(31), agent: null);

        await fixture.Sweep().SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyDeleted("tenant-a", "a-10d");
        fixture.VerifyKept("tenant-a", "b-10d");
        fixture.VerifyKept("tenant-a", "none-10d");
        fixture.VerifyDeleted("tenant-a", "b-31d");
        fixture.VerifyDeleted("tenant-a", "none-31d");
    }

    [Fact]
    public async Task AgentPolicyWithNullRetention_MeansNeverExpireEvenUnderATenantRetention()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", agent: null, TimeSpan.FromDays(30));
        await fixture.PolicyAsync("tenant-a", AgentA, retention: null);
        await fixture.WriteAsync("tenant-a", "a-40d", TimeSpan.FromDays(40), AgentA);
        await fixture.WriteAsync("tenant-a", "other-31d", TimeSpan.FromDays(31), AgentB);

        await fixture.Sweep().SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyKept("tenant-a", "a-40d");
        fixture.VerifyDeleted("tenant-a", "other-31d");
    }

    [Fact]
    public async Task AnEntryWrittenBeforeTheAgentWasRecorded_FollowsTheTenantPolicy()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", agent: null, TimeSpan.FromDays(30));
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(7));
        await fixture.WriteAsync("tenant-a", "legacy-20d", TimeSpan.FromDays(20), agent: null);
        await fixture.WriteAsync("tenant-a", "legacy-40d", TimeSpan.FromDays(40), agent: null);

        await fixture.Sweep().SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyKept("tenant-a", "legacy-20d");
        fixture.VerifyDeleted("tenant-a", "legacy-40d");
    }

    [Fact]
    public async Task Backend_JudgesAMemoryByTheAgentNamedInItsAuditEntryAndFallsBackToTheTenantPolicy()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", agent: null, TimeSpan.FromDays(30));
        await fixture.PolicyAsync("tenant-a", AgentA, retention: null);
        await fixture.PolicyAsync("tenant-a", AgentB, TimeSpan.FromDays(7));
        await fixture.WriteAsync("tenant-a", "never-expires", TimeSpan.FromDays(40), AgentA);
        await fixture.WriteAsync("tenant-a", "by-b", TimeSpan.FromDays(10), AgentB);
        // The audit entries of by-b and never-expires stay live, so the audit path decides them too; the backend path must
        // reach the same verdict for references the audit store alone would not list.
        var backend = new AgedBackend(
            ("never-expires", TimeSpan.FromDays(40)),
            ("by-b", TimeSpan.FromDays(10)),
            ("no-audit-20d", TimeSpan.FromDays(20)),
            ("no-audit-40d", TimeSpan.FromDays(40)));

        await fixture.Sweep(backend).SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyKept("tenant-a", "never-expires");
        fixture.VerifyKept("tenant-a", "no-audit-20d");
        fixture.VerifyDeleted("tenant-a", "no-audit-40d");
        // by-b is deleted once by the audit path; the backend path may repeat the idempotent delete.
        fixture.Memory.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "by-b", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task Backend_AMemoryWithoutAuditEntryIsKeptWhenOnlyAnAgentHasRetention()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(7));
        var backend = new AgedBackend(("no-audit", TimeSpan.FromDays(20)));

        await fixture.Sweep(backend).SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyKept("tenant-a", "no-audit");
    }

    [Fact]
    public async Task Sweeping_NeverReadsOrDeletesAnotherTenantsMemories_AndAgentPoliciesDoNotCrossTenants()
    {
        var fixture = new Fixture();
        // Tenant A gives the agent 1 day; tenant B has only a 30-day tenant policy and a memory written by the same agent id.
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(1));
        await fixture.PolicyAsync("tenant-b", agent: null, TimeSpan.FromDays(30));
        await fixture.WriteAsync("tenant-a", "a-5d", TimeSpan.FromDays(5), AgentA);
        await fixture.WriteAsync("tenant-b", "b-5d", TimeSpan.FromDays(5), AgentA, user: "user-9");
        await fixture.WriteAsync("tenant-b", "b-40d", TimeSpan.FromDays(40), AgentA, user: "user-9");

        await fixture.Sweep().SweepExpiredMemoriesAsync(Ct);

        fixture.VerifyDeleted("tenant-a", "a-5d");
        fixture.VerifyKept("tenant-b", "b-5d", user: "user-9");
        fixture.VerifyDeleted("tenant-b", "b-40d", user: "user-9");
        fixture.Memory.Verify(
            service => service.DeleteAsync("tenant-a", "user-9", It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Backend_AFailingDeleteIsLoggedAndTheSweepDoesNotLoop()
    {
        var fixture = new Fixture();
        await fixture.PolicyAsync("tenant-a", AgentA, TimeSpan.FromDays(7));
        await fixture.WriteAsync("tenant-a", "stuck", TimeSpan.FromDays(10), AgentA);
        fixture.Memory
            .Setup(service => service.DeleteAsync("tenant-a", "user-1", "stuck", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("backend down"));
        var backend = new AgedBackend(("stuck", TimeSpan.FromDays(10)));

        await fixture.Sweep(backend).SweepExpiredMemoriesAsync(Ct);

        fixture.Memory.Verify(
            service => service.DeleteAsync("tenant-a", "user-1", "stuck", It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task SaveAsync_RecordsTheWritingAgentInTheAuditEntry()
    {
        var audit = new InMemoryMemoryAuditStore();
        var service = new CompositeMemoryService([new RecordingMemoryBackend("fulltext")], auditStore: audit);

        var withAgent = await service.SaveAsync("tenant-a", "user-1", Command("one"), AgentA, Ct);
        var withoutAgent = await service.SaveAsync("tenant-a", "user-1", Command("two"), cancellationToken: Ct);

        Assert.Equal(AgentA, (await audit.GetWriteEntryAsync("tenant-a", withAgent.Id, Ct))!.AgentId);
        Assert.Null((await audit.GetWriteEntryAsync("tenant-a", withoutAgent.Id, Ct))!.AgentId);
    }

    private static SaveMemoryCommand Command(string content)
        => new(content, Guid.NewGuid().ToString(), Guid.CreateVersion7().ToString(), "preference", 4, "Useful in future conversations");

    /// <summary>A backend that knows the age of each memory and lists only those older than the cutoff, oldest first.</summary>
    private sealed class AgedBackend(params (string Id, TimeSpan Age)[] memories) : IMemoryBackend, IExpirableMemoryBackend
    {
        private readonly List<(string Id, DateTimeOffset CreatedAt)> _memories =
            memories.Select(memory => (memory.Id, DateTimeOffset.UtcNow - memory.Age)).ToList();

        public string BackendName => "aged";
        public ModuleCategory? RequiredCategory => null;

        public Task<IReadOnlyList<ExpiredMemoryRef>> ListExpiredAsync(
            string tenantId, DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExpiredMemoryRef>>(
                _memories
                    .Where(memory => memory.CreatedAt < olderThan)
                    .OrderBy(memory => memory.CreatedAt)
                    .Take(limit)
                    .Select(memory => new ExpiredMemoryRef(tenantId, "user-1", memory.Id))
                    .ToArray());

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }
}
