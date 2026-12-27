using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>An agent with a response schema asks the model for it and validates the final answer.</summary>
public sealed class StructuredOutputRuntimeTests
{
    private const string Schema = """
        {"type":"object","properties":{"label":{"type":"string","enum":["spam","ham"]},"score":{"type":"number"}},
         "required":["label","score"],"additionalProperties":false}
        """;

    [Fact]
    public async Task AnAgentWithASchema_SendsItAsTheResponseFormat_AndCompletesOnAConformingAnswer()
    {
        var model = new ScriptedModel("""{"label":"spam","score":0.9}""");
        var (events, _) = await RunAsync(model, new AgentResponseSchema("classification", Schema, Strict: false));

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        // The completion event carries the structured answer as it was produced.
        Assert.Equal(
            """{"label":"spam","score":0.9}""",
            JsonSerializer.SerializeToElement(events[^1].Data).GetProperty("output").GetString());
        var options = Assert.Single(model.Options);
        var format = Assert.IsType<ChatResponseFormatJson>(options.ResponseFormat);
        Assert.Equal("classification", format.SchemaName);
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(Schema).RootElement, format.Schema!.Value));
        Assert.True(StructuredOutputErrors.TryGetRequest(options, out var request));
        Assert.False(request.Strict);
    }

    [Fact]
    public async Task AnAgentWithoutASchema_SendsNoResponseFormatAndNoExtraOptions()
    {
        var model = new ScriptedModel("just text");
        var (events, _) = await RunAsync(model, schema: null);

        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        var options = Assert.Single(model.Options);
        Assert.Null(options.ResponseFormat);
        Assert.Null(options.AdditionalProperties);
    }

    [Theory]
    [InlineData("""{"label":"maybe","score":1}""")]
    [InlineData("""{"label":"spam"}""")]
    [InlineData("""{"label":"spam","score":1,"extra":true}""")]
    [InlineData("This is not JSON at all")]
    public async Task AViolatingAnswer_EndsTheRunWithTheStableCode_WithoutAnotherModelCall(string answer)
    {
        var model = new ScriptedModel(answer);
        var (events, logger) = await RunAsync(model, new AgentResponseSchema("classification", Schema));

        var failed = events[^1];
        Assert.Equal(AgentRunEventType.RunFailed, failed.Type);
        Assert.Contains("response schema", failed.Message);
        var data = JsonSerializer.Serialize(failed.Data);
        Assert.Contains(StructuredOutputErrors.InvalidCode, data);
        Assert.Equal(1, model.Calls);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        // The event never carries the raw text; the log does, and the logging pipeline redacts it.
        Assert.DoesNotContain(answer, failed.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(answer, data, StringComparison.Ordinal);
        var logged = Assert.Single(logger.Entries, entry => entry.Properties.ContainsKey("RawOutput"));
        Assert.Equal(answer, logged.Properties["RawOutput"]);
    }

    [Fact]
    public async Task AnUnusableSchema_FailsTheRunBeforeAnyModelCall_WithItsOwnCode()
    {
        var model = new ScriptedModel("{}");
        var (events, _) = await RunAsync(model, new AgentResponseSchema("bad name!", Schema));

        Assert.Equal(AgentRunEventType.RunFailed, events[^1].Type);
        Assert.Equal(0, model.Calls);
        var data = JsonSerializer.Serialize(events[^1].Data);
        Assert.Contains("response_schema_invalid", data);
        Assert.DoesNotContain(StructuredOutputErrors.InvalidCode, data);
    }

    [Fact]
    public async Task AProviderThatRefusesTheFormat_EndsTheRunAfterOneCallWithTheStableCode()
    {
        var model = new ScriptedModel("{}") { Failure = StructuredOutputErrors.Unsupported("pollinations", "no structured output support.") };
        List<AgentRunEvent> events = [];
        Exception? surfaced = null;
        try
        {
            (events, _) = await RunAsync(model, new AgentResponseSchema("classification", Schema));
        }
        catch (Exception ex)
        {
            surfaced = ex;
        }

        // The runtime either ends the run as failed or surfaces the provider error; both name the stable code and
        // neither retries the call (a context-length retry must not swallow it).
        Assert.Equal(1, model.Calls);
        var text = surfaced?.Message ?? events[^1].Message + JsonSerializer.Serialize(events[^1].Data);
        Assert.Contains(StructuredOutputErrors.UnsupportedCode, text);
        if (surfaced is null)
        {
            Assert.Equal(AgentRunEventType.RunFailed, events[^1].Type);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ATaggedAgent_SendsItsSchemaOnlyOutsideAConversation(bool inSession, bool sent)
    {
        var ct = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Classifier", "Desc", "Classify.") with
        {
            ResponseSchema = new AgentResponseSchema("classification", Schema, Strict: false),
            Tags = [AgentDefinitions.SchemaOutsideConversationsTag]
        };
        registry.Register(agent);
        var model = new ScriptedModel("""{"label":"spam","score":0.9}""");
        var chats = new Lari.AI.Runtime.Conversations.Infrastructure.InMemory.InMemoryChatStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(model), sessionStore: chats, messageStore: chats);

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Is this spam?")
                {
                    TenantId = "tenant-1",
                    UserId = "user-1",
                    SessionId = inSession ? Guid.NewGuid().ToString() : null
                },
                cancellationToken: ct)
            .ToListAsync(ct);

        Assert.Equal(sent, Assert.Single(model.Options).ResponseFormat is ChatResponseFormatJson);
    }

    [Fact]
    public async Task TheInMemoryRegistryKeepsTheResponseSchema()
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Classifier", "Desc") with
        {
            ResponseSchema = new AgentResponseSchema("classification", Schema, Strict: false)
        };
        await registry.RegisterAsync(agent, TestContext.Current.CancellationToken);

        var loaded = await registry.GetAsync(agent.Id, agent.TenantId, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(agent.ResponseSchema, loaded!.ResponseSchema);
    }

    private static async Task<(List<AgentRunEvent> Events, CapturingLogger Logger)> RunAsync(ScriptedModel model, AgentResponseSchema? schema)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Classifier", "Desc", "Classify.") with { ResponseSchema = schema };
        registry.Register(agent);
        var logger = new CapturingLogger();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(model),
            logger: logger);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Is this spam?") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        return (events, logger);
    }

    private sealed class ScriptedModel(string answer) : IChatClient
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; init; }
        public List<ChatOptions> Options { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            Options.Add(options!);
            await Task.Yield();
            if (Failure is not null)
            {
                throw Failure;
            }

            yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent(answer) } };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata)
                ? new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha")
                : null;

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger : ILogger<InMemoryAgentRuntime>
    {
        public List<(LogLevel Level, Dictionary<string, object?> Properties)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    properties[pair.Key] = pair.Value;
                }
            }

            Entries.Add((logLevel, properties));
        }
    }
}
