using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Agents.Execution.Faults;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Generation;

/// <summary>A media generation made by a tool is an event of the run, with its cost, and is not counted against the run's cost ceiling.</summary>
public sealed class GenerationRunEventTests
{
    [Fact]
    public async Task AGenerationOfAToolCallIsPublishedOnceWithItsCost()
    {
        var events = await RunAsync(new ToolGeneration("image", "acme", "pic", 0.04m, "USD", "acme:image:1"), repeat: 2);

        var recorded = Assert.Single(events, e => e.Type == AgentRunEventType.GenerationRecorded);
        var data = Assert.IsType<LariGenerationRecorded>(recorded.Data);
        Assert.Equal(new LariGenerationRecorded("image", "acme", "pic", 0.04m, "USD"), data);
        Assert.Contains("acme/pic", recorded.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AGenerationWithoutAPriceSaysSoAndNeverReportsZero()
    {
        var events = await RunAsync(new ToolGeneration("video", "acme", null, null, null, "acme:video:2"));

        var data = Assert.IsType<LariGenerationRecorded>(Assert.Single(events, e => e.Type == AgentRunEventType.GenerationRecorded).Data);
        Assert.Null(data.EstimatedCost);
        Assert.Null(data.Currency);
    }

    private static async Task<List<AgentRunEvent>> RunAsync(ToolGeneration generation, int repeat = 1)
    {
        var agent = AgentDefinitions.CreateDefault("Painter", "Paints.", "You paint.") with
        {
            Tools = [new ToolDescriptor("paint", "Paints.", [])]
        };
        var chat = new InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(new ScriptedChatClient(
                [ScriptedTurn.Calls(("paint", "call-1", new Dictionary<string, object?>())), ScriptedTurn.Text("Done.")])),
            toolInvoker: new PaintingInvoker(generation, repeat),
            runStore: new InMemoryRunStore(),
            sessionStore: chat,
            messageStore: chat);
        return await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Paint.") { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString() },
            TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken);
    }

    private sealed class PaintingInvoker(ToolGeneration generation, int repeat) : IToolInvoker
    {
        public ValueTask<ToolInvocationResult> InvokeAsync(ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            // What the cost-recording generation client does inside a tool; a result read twice is one generation.
            for (var i = 0; i < repeat; i++) ToolModelSpend.ReportGeneration(generation);
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "painted"));
        }
    }
}
