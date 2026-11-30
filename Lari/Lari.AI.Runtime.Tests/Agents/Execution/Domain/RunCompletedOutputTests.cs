using System.Text.Json;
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
/// The <c>RunCompleted</c> event carries the final response of the run (clipped to 4,000 characters, as the
/// <c>RunStarted</c> input is), so the run trace shows the answer. A run that did not complete carries no output.
/// </summary>
public sealed class RunCompletedOutputTests
{
    private const int Clip = 4000;

    private static JsonElement Data(AgentRunEvent evt) => JsonSerializer.SerializeToElement(evt.Data);

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            yield return new ChatResponseUpdate { Contents = { new TextContent(chunk) } };
            await Task.Yield();
        }
    }

    private static async Task<List<AgentRunEvent>> RunAsync(string input, params string[] chunks)
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => Stream(chunks));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client.Object));
        return await runtime.RunAsync(new AgentRunRequest(agent.Id, input) { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ModelLoop_CarriesTheAssembledFinalResponse()
    {
        var events = await RunAsync("hi", "Hello ", "there.");

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted));
        Assert.Equal("Hello there.", data.GetProperty("output").GetString());
        Assert.Equal(12, data.GetProperty("outputCharacters").GetInt32());
        Assert.False(data.GetProperty("outputTruncated").GetBoolean());
    }

    [Fact]
    public async Task ModelLoop_ClipsALongResponseAndFlagsIt()
    {
        var events = await RunAsync("hi", new string('a', 3000), new string('b', 3000));

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted));
        var output = data.GetProperty("output").GetString()!;
        Assert.Equal(Clip, output.Length);
        Assert.Equal(new string('a', 3000) + new string('b', 1000), output);
        Assert.Equal(6000, data.GetProperty("outputCharacters").GetInt32());
        Assert.True(data.GetProperty("outputTruncated").GetBoolean());
        // The stream keeps every delta: only the terminal event is clipped.
        Assert.Equal(6000, events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Sum(e => e.Message.Length));
    }

    [Fact]
    public async Task ModelLoop_AResponseOfExactlyTheLimitIsNotFlaggedAsClipped()
    {
        var events = await RunAsync("hi", new string('x', Clip));

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted));
        Assert.Equal(Clip, data.GetProperty("output").GetString()!.Length);
        Assert.False(data.GetProperty("outputTruncated").GetBoolean());
    }

    [Fact]
    public async Task ModelLoop_TheClipDoesNotSplitASurrogatePair()
    {
        // The pair starts at index 3999, so the clip ends one character earlier instead of cutting it in half.
        var events = await RunAsync("hi", new string('a', Clip - 1) + "\U0001F600" + "tail");

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted));
        var output = data.GetProperty("output").GetString()!;
        Assert.Equal(Clip - 1, output.Length);
        Assert.True(data.GetProperty("outputTruncated").GetBoolean());
        Assert.False(char.IsHighSurrogate(output[^1]));
    }

    [Fact]
    public async Task ModelLoop_AfterAToolRound_CarriesOnlyTheTextOfTheLastResponse()
    {
        var child = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [child.Id]);
        var client = new Mock<IChatClient>();
        client
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(DelegationTurn("Let me ask the specialist. "))
            .Returns(Stream("The report says X."))
            .Returns(Stream("Specialist says: ", "X."));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, child]),
            chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = await runtime.RunAsync(new AgentRunRequest(parent.Id, "Go") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var rootRunId = events[0].RunId;
        var rootCompleted = Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == rootRunId);
        Assert.Equal("Specialist says: X.", Data(rootCompleted).GetProperty("output").GetString());

        // The delegated child ends with its own response on its own run, so the child's trace shows it too.
        var childCompleted = Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId != rootRunId);
        Assert.Equal("The report says X.", Data(childCompleted).GetProperty("output").GetString());
    }

    [Fact]
    public async Task Deterministic_CarriesTheOutputText()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]));

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        var data = Data(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted));
        var streamed = string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message));
        Assert.Equal(streamed, data.GetProperty("output").GetString());
        Assert.False(data.GetProperty("outputTruncated").GetBoolean());
    }

    [Fact]
    public async Task ARunWithoutIterations_CompletesWithNoOutputData()
    {
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant");
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]), runtimeLimits: new RuntimeLimits(MaxIterations: 0));

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Null(Assert.Single(events, e => e.Type == AgentRunEventType.RunCompleted).Data);
    }

    [Fact]
    public async Task AFailedRun_CarriesNoOutput()
    {
        // The model answers with neither text nor a tool call: the run fails and the event has no response.
        var events = await RunAsync("hi");

        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain("\"output\"", JsonSerializer.Serialize(failed.Data));
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> DelegationTurn(string text)
    {
        var update = new ChatResponseUpdate { Contents = { new TextContent(text) } };
        update.Contents.Add(new FunctionCallContent(
            "call_1", "delegate_to_specialist", new Dictionary<string, object?> { ["task"] = "Summarize the report." }));
        yield return update;
        await Task.Yield();
    }
}
