using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using System.Diagnostics;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public class RuntimeLimitsEnforcementTests
{
    [Fact]
    public void RuntimeLimits_Default_HasTheSpecMandatedTimeouts()
    {
        var limits = RuntimeLimits.Default;

        Assert.Equal(TimeSpan.FromMinutes(5), limits.MaxExecutionDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), limits.MaxIndividualToolDuration);
    }

    [Fact]
    public async Task RunAsync_CancelsAToolCallThatExceedsMaxIndividualToolDuration()
    {
        var registry = new InMemoryAgentRegistry();
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new HangingTool(), cancellationToken: TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault("SlowToolAgent", "Desc", "System Prompt") with
        {
            Tools = new List<ToolDescriptor> { new ToolDescriptor("hang_forever", "Never returns", []) }
        };
        registry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerableWithTool("hang_forever", "call-hang"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry),
            runtimeLimits: new RuntimeLimits(
                MaxExecutionDuration: TimeSpan.FromSeconds(5),
                MaxIndividualToolDuration: TimeSpan.FromMilliseconds(100)));

        var stopwatch = Stopwatch.StartNew();
        var results = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Use the hanging tool.") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        stopwatch.Stop();

        // The tool itself waits on a 30s delay; if the per-tool timeout
        // (100ms) weren't enforced, this test would need ~30s (or hang,
        // since the mock only returns one response). A generous upper bound
        // well under that proves the cancellation actually cut the call
        // short instead of the loop just happening to finish quickly.
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"Expected the hung tool call to be cancelled quickly, but the run took {stopwatch.Elapsed}.");
        Assert.Contains(
            results,
            e => e.Type == AgentRunEventType.ToolCallCompleted
                && e.Message.Contains("hang_forever", StringComparison.Ordinal));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerableWithTool(string toolName, string callId)
    {
        yield return new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, toolName) } };
        await Task.Yield();
    }

    private sealed class HangingTool
    {
        [Description("Never returns until cancelled.")]
        [LariTool("hang_forever", Risk = ToolRisk.ReadOnly)]
        public async Task<string> HangForeverAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return "should never get here";
        }
    }
}
