using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Infrastructure;

/// <summary>
/// An agent id alone never reaches another tenant's agent. A lookup names the tenant, and only the
/// tenant's own agents and system-shared agents (empty <c>TenantId</c>) are returned.
/// </summary>
public sealed class AgentRegistryTenantVisibilityTests
{
    [Fact]
    public async Task GetAsync_ReturnsAnAgentOnlyToItsOwnerOrToEveryoneForASharedAgent()
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var privateAgent = AgentDefinitions.CreateDefault("Private", "Owned by tenant-a", "prompt") with
        {
            TenantId = "tenant-a"
        };
        var sharedAgent = AgentDefinitions.CreateDefault("Shared", "System-shared", "prompt") with
        {
            TenantId = string.Empty
        };
        registry.Register(privateAgent);
        registry.Register(sharedAgent);

        Assert.NotNull(await registry.GetAsync(privateAgent.Id, "tenant-a", cancellationToken: ct));
        Assert.Null(await registry.GetAsync(privateAgent.Id, "tenant-b", cancellationToken: ct));
        Assert.NotNull(await registry.GetAsync(sharedAgent.Id, "tenant-a", cancellationToken: ct));
        Assert.NotNull(await registry.GetAsync(sharedAgent.Id, "tenant-b", cancellationToken: ct));
    }
}
