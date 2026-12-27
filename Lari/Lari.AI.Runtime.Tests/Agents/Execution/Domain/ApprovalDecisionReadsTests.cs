using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A tool decision reads the paused run once, however many checks it runs.</summary>
public sealed class ApprovalDecisionReadsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADecisionReadsThePausedRunOnce(bool approve)
    {
        var ct = TestContext.Current.CancellationToken;
        var plan = new FaultPlan();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("PrivilegedAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new("CardBlock", "Blocks a card", []) { Risk = ToolRisk.Privileged } }
        };
        registry.Register(agent);
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => CallAsync());
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            runStore: new FaultyRunStore(new InMemoryRunStore(), plan));
        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "block it") { TenantId = string.Empty, UserId = "requester-1" },
                cancellationToken: ct)
            .ToListAsync(ct);
        var before = plan.CallsOf("GetAsync");

        if (approve)
        {
            await runtime.ApproveToolAsync(events[0].RunId, string.Empty, "call-priv", decidedBy: "approver-2", cancellationToken: ct);
        }
        else
        {
            await runtime.RejectToolAsync(events[0].RunId, string.Empty, "call-priv", "no", decidedBy: "approver-2", cancellationToken: ct);
        }

        Assert.Equal(1, plan.CallsOf("GetAsync") - before);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallAsync()
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent("call-priv", "CardBlock") } };
        await Task.Yield();
    }
}
