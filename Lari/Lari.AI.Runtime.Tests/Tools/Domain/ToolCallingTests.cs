using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public class ToolCallingTests
{
    [Fact]
    public async Task RunAsync_WhenModelReturnsToolCall_ExecutesToolAndReiterates()
    {
        // Arrange
        var toolRegistry = new InMemoryToolRegistry();
        var weatherTool = new WeatherTool();
        await toolRegistry.RegisterAsync(weatherTool, cancellationToken: TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault(
            "WeatherAgent",
            "I tell the weather.",
            systemPrompt: "Use tools.",
            tools: await toolRegistry.ListAsync(new ToolQuery(), TestContext.Current.CancellationToken)
        );

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();

        // First call: returns a tool call
        var toolCall = new FunctionCallContent("call_123", "GetWeather", new Dictionary<string, object?> { ["city"] = "Porto" });
        var firstResponseMsg = new ChatMessage(ChatRole.Assistant, (string?)null);
        firstResponseMsg.Contents.Add(toolCall);
        var firstResponse = new ChatResponse(firstResponseMsg)
        {
            FinishReason = ChatFinishReason.ToolCalls
        };

        // Second call: returns text based on tool result
        var secondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "It's 20 degrees in Porto."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(firstResponse))
            .Returns(ToAsyncEnumerable(secondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry
        );

        var request = new AgentRunRequest(agent.Id, "How is the weather in Porto?") { TenantId = string.Empty };

        // Act
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(request, TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        // Assert
        Assert.Equal("Model requested 1 tool call: GetWeather.", Assert.Single(events, e => e.Type == AgentRunEventType.ToolCallRequested).Message);
        Assert.Contains(events, e => e.Type == AgentRunEventType.ToolCallStarted && e.Message.Contains("GetWeather"));
        Assert.Contains(events, e => e.Type == AgentRunEventType.ToolCallCompleted);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message.Contains("20 degrees"));
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_DeterministicLoopWithDuplicateToolToken_InvokesToolOnEveryStep()
    {
        var toolRegistry = new InMemoryToolRegistry();
        var countingTool = new CountingTool();
        await toolRegistry.RegisterAsync(countingTool, cancellationToken: TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault(
            "DeterministicIdempotentAgent",
            "Deterministic path",
            systemPrompt: "Use tools.",
            tools: await toolRegistry.ListAsync(new ToolQuery(), TestContext.Current.CancellationToken));

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        // No chat client provider registration for this agent => deterministic loop.
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            toolRegistry: toolRegistry,
            chatClientProvider: new DefaultChatClientProvider());

        await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "tool-seq:CountHit,CountHit") { TenantId = string.Empty, ExecutionMode = AgentRunExecutionMode.Deterministic },
            TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, countingTool.CallCount);
    }

    [Fact]
    public async Task RunAsync_MaterializesLargeToolResultBeforeAppendingItToTheModelContext()
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(),
            $"lari-runtime-large-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);

        try
        {
            var toolRegistry = new InMemoryToolRegistry();
            await toolRegistry.RegisterAsync(
                new LargeOutputTool(),
                cancellationToken: TestContext.Current.CancellationToken);
            var agent = AgentDefinitions.CreateDefault(
                "LargeOutputAgent",
                "Handles large results.",
                tools: await toolRegistry.ListAsync(
                    ToolQuery.All,
                    cancellationToken: TestContext.Current.CancellationToken));
            var agentRegistry = new InMemoryAgentRegistry([agent]);

            var firstMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
            firstMessage.Contents.Add(new FunctionCallContent("call-large", "GetLargeOutput"));
            var firstResponse = new ChatResponse(firstMessage)
            {
                FinishReason = ChatFinishReason.ToolCalls
            };
            var secondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."));
            // What the model is given is what the tool result became: record the messages of every model call.
            var calls = 0;
            var modelInputs = new List<List<ChatMessage>>();
            var client = new Mock<IChatClient>();
            client
                .Setup(candidate => candidate.GetStreamingResponseAsync(
                    It.IsAny<IEnumerable<ChatMessage>>(),
                    It.IsAny<ChatOptions>(),
                    It.IsAny<CancellationToken>()))
                .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>(
                    (messages, _, _) => modelInputs.Add(messages.ToList()))
                .Returns(() => ++calls == 1 ? ToAsyncEnumerable(firstResponse) : ToAsyncEnumerable(secondResponse));

            var runtime = new InMemoryAgentRuntime(
                agentRegistry: agentRegistry,
                chatClientProvider: new DefaultChatClientProvider(client.Object),
                toolRegistry: toolRegistry,
                toolOutputMaterializer: new DefaultToolOutputMaterializer(workingDirectory));

            await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Run the large tool.") { TenantId = string.Empty },
                TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(2, modelInputs.Count);
            var materializedResult = modelInputs[1]
                .SelectMany(message => message.Contents)
                .OfType<FunctionResultContent>()
                .Single(result => result.CallId == "call-large")
                .Result?.ToString();
            Assert.NotNull(materializedResult);
            Assert.Contains("exceeded 200 lines", materializedResult!, StringComparison.Ordinal);
            Assert.Single(Directory.GetFiles(
                Path.Combine(workingDirectory, ".lari-temp"),
                "*.txt",
                SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(workingDirectory))
            {
                Directory.Delete(workingDirectory, recursive: true);
            }
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(ChatResponse response)
    {
        var message = response.Messages.FirstOrDefault();
        if (message != null)
        {
            yield return new ChatResponseUpdate
            {
                Role = message.Role,
                Contents = message.Contents,
                FinishReason = response.FinishReason
            };
        }
        await Task.Yield();
    }
}

public class WeatherTool
{
    [Description("Gets the weather for a city.")]
    [LariTool("GetWeather")]
    public string GetWeather(string city)
    {
        return $"The weather in {city} is 20 degrees.";
    }
}

public sealed class CountingTool
{
    public int CallCount { get; private set; }

    [Description("Counts how many times it was invoked.")]
    [LariTool("CountHit")]
    public string CountHit()
    {
        CallCount++;
        return $"count:{CallCount}";
    }
}

public sealed class LargeOutputTool
{
    [Description("Returns a multi-line result for output-materialization tests.")]
    [LariTool("GetLargeOutput")]
    public string GetLargeOutput()
        => string.Join("\n", Enumerable.Range(1, 201).Select(index => $"line {index}"));
}
