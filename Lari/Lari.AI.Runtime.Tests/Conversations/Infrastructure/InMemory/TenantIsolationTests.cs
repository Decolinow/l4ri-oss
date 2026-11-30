using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.Infrastructure.InMemory;

public class TenantIsolationTests
{
    [Fact]
    public async Task ChatSessionStore_UpsertAsync_RejectsCrossTenantOverwrite()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);

        var forged = new ChatSession(sessionId, "tenant-b", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            async () => await store.UpsertAsync(forged, cancellationToken: TestContext.Current.CancellationToken));

        var stillOwnedByTenantA = await store.GetAsync(sessionId, "tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("tenant-a", stillOwnedByTenantA!.TenantId);
    }

    [Fact]
    public async Task ChatSessionStore_UpsertAsync_AllowsSameTenantUpdate()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        await store.UpsertAsync(new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow), cancellationToken: TestContext.Current.CancellationToken);

        var updated = new ChatSession(sessionId, "tenant-a", DateTimeOffset.UtcNow)
        {
            Title = "Renamed"
        };
        await store.UpsertAsync(updated, cancellationToken: TestContext.Current.CancellationToken);

        var result = await store.GetAsync(sessionId, "tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Renamed", result!.Title);
    }

    [Fact]
    public async Task AgentRegistry_ListAsync_ByTenant_ExcludesOtherTenantsPrivateAgents()
    {
        var registry = new InMemoryAgentRegistry();
        var tenantAAgent = AgentDefinitions.CreateDefault("TenantAAgent", "desc", "prompt")
            with
        { TenantId = "tenant-a" };
        var tenantBAgent = AgentDefinitions.CreateDefault("TenantBAgent", "desc", "prompt")
            with
        { TenantId = "tenant-b" };
        var sharedAgent = AgentDefinitions.CreateDefault("SharedAgent", "desc", "prompt")
            with
        { TenantId = string.Empty };
        registry.Register(tenantAAgent);
        registry.Register(tenantBAgent);
        registry.Register(sharedAgent);

        var visibleToTenantA = await registry.ListAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(visibleToTenantA, a => a.Name == "TenantAAgent");
        Assert.Contains(visibleToTenantA, a => a.Name == "SharedAgent");
        Assert.DoesNotContain(visibleToTenantA, a => a.Name == "TenantBAgent");
    }
}
