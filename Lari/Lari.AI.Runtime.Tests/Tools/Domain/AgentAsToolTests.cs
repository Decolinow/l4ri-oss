using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>Agents are not tools: the registry does not publish them, whatever the query asks for.</summary>
public class AgentAsToolTests
{
    private static InMemoryToolRegistry RegistryWith(params AgentDefinition[] agents) =>
        new(new InMemoryAgentRegistry(agents));

    [Fact]
    public async Task ToolRegistry_DoesNotExposeAgentsAsTools()
    {
        var registry = RegistryWith(AgentDefinitions.CreateDefault("Sumarizador", "Sumariza textos longos"));

        var tools = await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken);
        var tenantTools = await registry.ListAsync(ToolQuery.All, "tenant-1", TestContext.Current.CancellationToken);

        Assert.DoesNotContain(tools, t => t.Name.StartsWith("agent_", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(tenantTools, t => t.Name.StartsWith("agent_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ToolRegistry_FilteringByAnAgentToolName_FindsNothing()
    {
        var registry = RegistryWith(
            AgentDefinitions.CreateDefault("Agent One", "Desc 1"),
            AgentDefinitions.CreateDefault("Agent Two", "Desc 2"));

        var tools = await registry.ListAsync(
            new ToolQuery { Names = ["agent_Agent_One"] }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(tools);
    }

    [Fact]
    public async Task GetDescriptorAsync_ForAnAgentToolName_ReturnsNothing()
    {
        var registry = RegistryWith(AgentDefinitions.CreateDefault("Weather", "Checking weather"));

        Assert.Null(await registry.GetDescriptorAsync("agent_Weather", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(await registry.GetDescriptorAsync("agent_Weather", "tenant-1", TestContext.Current.CancellationToken));
    }
}
