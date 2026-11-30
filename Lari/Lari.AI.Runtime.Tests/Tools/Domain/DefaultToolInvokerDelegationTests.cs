using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>
/// The invoker runs registered tools only. Delegation to an agent goes through the runtime's coordinator; its behaviour
/// (honest results, no shared session, depth, cycles, limits, access) is covered by <c>PlanDelegationTests</c> and
/// <c>DelegationTests</c>.
/// </summary>
public sealed class DefaultToolInvokerDelegationTests
{
    [Fact]
    public async Task InvokeAsync_UnknownTool_ReturnsErrorResult()
    {
        var invoker = new DefaultToolInvoker(new InMemoryToolRegistry());

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("tool-1", "no_such_tool", "{}", AgentRunId.Create(), "tenant-1"),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("not registered", result.Response);
    }

    [Theory]
    [InlineData("agent_Helper")]
    [InlineData("agent_Disabled")]
    public async Task InvokeAsync_AnAgentName_IsNotATool(string toolName)
    {
        var helper = AgentDefinitions.CreateDefault("Helper", "Helps");
        var disabled = AgentDefinitions.CreateDefault("Disabled", "Disabled agent") with { IsEnabled = false };
        var registry = new InMemoryAgentRegistry([helper, disabled]);
        var invoker = new DefaultToolInvoker(new InMemoryToolRegistry(registry));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("tool-1", toolName, "{\"input\":\"hi\"}", AgentRunId.Create(), "tenant-1"),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("not registered", result.Response);
    }
}
