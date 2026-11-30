using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A Privileged tool needs human approval even when the descriptor does not set
/// RequiresApproval. The approval gate uses <see cref="ToolDescriptor.EffectiveRequiresApproval"/>.
/// </summary>
public sealed class PrivilegedApprovalGateTests
{
    [Fact]
    public async Task RunAsync_WithPrivilegedToolWithoutExplicitFlag_PausesForApproval()
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("PrivilegedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor>
            {
                new ToolDescriptor("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged }
            }
        };
        registry.Register(agent);

        var mock = new Mock<IChatClient>();
        mock.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => CallAsync("CardBlock", "call-priv"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mock.Object),
            runStore: new InMemoryRunStore());

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "block it") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.ApprovalRequested);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallAsync(string name, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, name) } };
        await Task.Yield();
    }
}
