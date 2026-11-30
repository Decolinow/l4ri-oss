using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// <c>lari.agent.run_outcomes</c> counts the terminal outcome of a run once: the runtime records it when it ends the
/// run, and does not record it a second time after the loop.
/// </summary>
public sealed class AgentRuntimeRunOutcomeMetricTests
{
    [Fact]
    public async Task RunAsync_ACompletedRun_RecordsOneCompletedOutcome()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var agentName = $"outcome-agent-{Guid.NewGuid():N}";
        var outcomes = new List<(long Value, string? Status)>();
        using var listener = Listen(agentName, outcomes);

        var registry = new InMemoryAgentRegistry();
        registry.Register(AgentDefinitions.CreateDefault(agentName, "Desc", "System Prompt"));
        var agent = (await registry.ListAsync("tenant-1", cancellationToken: cancellationToken)).Single(a => a.Name == agentName);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(Client().Object));

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" }, cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var outcome = Assert.Single(outcomes);
        Assert.Equal(1, outcome.Value);
        Assert.Equal("completed", outcome.Status);
    }

    private static MeterListener Listen(string agentName, List<(long Value, string? Status)> outcomes)
    {
        // The meter is process wide and test classes run in parallel: the agent name is unique to this test.
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.agent.run_outcomes")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            string? agent = null;
            string? status = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "agent") agent = tag.Value?.ToString();
                if (tag.Key == "status") status = tag.Value?.ToString();
            }

            if (agent == agentName)
            {
                lock (outcomes) outcomes.Add((measurement, status));
            }
        });
        listener.Start();
        return listener;
    }

    private static Mock<IChatClient> Client()
    {
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Stream());
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        return client;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent("Hello") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 5, OutputTokenCount = 2 }) } };
    }
}
