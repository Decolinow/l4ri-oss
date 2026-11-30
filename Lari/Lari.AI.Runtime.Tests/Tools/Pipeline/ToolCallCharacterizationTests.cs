using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Pipeline;

/// <summary>
/// Pins what each origin of a tool call does today: the events in order, their data and the text the
/// model receives. They guard the refactoring of the tool-call path.
/// </summary>
public class ToolCallCharacterizationTests
{
    private sealed record Outcome(
        IReadOnlyList<AgentRunEvent> Events,
        IReadOnlyList<string> ModelResults);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Trace(IEnumerable<AgentRunEvent> events)
        => string.Join(
            ",",
            events
                .Where(e => e.Type is AgentRunEventType.ToolCallRequested or AgentRunEventType.ToolCallStarted
                    or AgentRunEventType.ToolCallCompleted or AgentRunEventType.ToolAuthorizationDenied
                    or AgentRunEventType.ApprovalRequested or AgentRunEventType.RunCompleted
                    or AgentRunEventType.RunFailed)
                .Select(e => e.Type.ToString()));

    private static JsonElement DataOf(AgentRunEvent evt)
        => JsonDocument.Parse(JsonSerializer.Serialize(evt.Data)).RootElement.Clone();

    private static AgentRunEvent Single(IEnumerable<AgentRunEvent> events, AgentRunEventType type)
        => Assert.Single(events, e => e.Type == type);

    private sealed class ScriptedChatClient(params IReadOnlyList<ChatResponseUpdate>[] script) : IChatClient
    {
        private int _next;

        public List<List<ChatMessage>> Requests { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Add(messages.ToList());
            var updates = script[Math.Min(_next++, script.Length - 1)];
            foreach (var update in updates)
            {
                yield return update;
            }

            await Task.Yield();
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static IReadOnlyList<ChatResponseUpdate> ToolCall(string callId, string name, Dictionary<string, object?>? arguments = null)
        => [new ChatResponseUpdate { Contents = { new FunctionCallContent(callId, name, arguments) } }];

    private static IReadOnlyList<ChatResponseUpdate> Text(string text)
        => [new ChatResponseUpdate(ChatRole.Assistant, text)];

    private static List<string> ResultTexts(ScriptedChatClient client)
    {
        // A transcript is resent on every model call, so the same result can appear in several requests.
        var last = client.Requests[^1];
        return last
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .Select(result => result.Result?.ToString() ?? string.Empty)
            .ToList();
    }

    private sealed class Fixture
    {
        public InMemoryToolRegistry Tools { get; } = new();
        public InMemoryRunStore RunStore { get; } = new();
        public InMemoryChatStore Chat { get; } = new();
        public ILariAuthorizationService? Authorization { get; set; }
        public RuntimeLimits? Limits { get; set; }
        public IToolOutputMaterializer? Materializer { get; set; }
        public IRunStepIdempotencyStore? Steps { get; set; }
        public Guid RunId { get; } = Guid.NewGuid();
        public AgentDefinition Agent { get; private set; } = null!;
        public InMemoryAgentRegistry Agents { get; } = new();
        public InMemoryAgentRuntime Runtime { get; private set; } = null!;

        public async Task BuildAsync(ScriptedChatClient client)
        {
            var tools = (await Tools.ListAsync(new ToolQuery(), Ct)).ToList();
            Agent = AgentDefinitions.CreateDefault("Pipeline agent", "d", systemPrompt: "Use tools.", tools: tools);
            Agents.Register(Agent);
            Runtime = new InMemoryAgentRuntime(
                agentRegistry: Agents,
                chatClientProvider: new DefaultChatClientProvider(client),
                toolRegistry: Tools,
                runStore: RunStore,
                sessionStore: Chat,
                messageStore: Chat,
                authorizationService: Authorization,
                runtimeLimits: Limits,
                toolOutputMaterializer: Materializer,
                runStepIdempotencyStore: Steps);
        }

        public AgentRunRequest Request(string input = "Go.")
            => new(Agent.Id, input) { TenantId = string.Empty, SessionId = Guid.NewGuid().ToString(), RunId = RunId };
    }

    private static async Task<Outcome> RunModelLoopAsync(
        ScriptedChatClient client,
        Func<InMemoryToolRegistry, Task> register,
        Action<Fixture>? configure = null)
    {
        var fixture = new Fixture();
        configure?.Invoke(fixture);
        await register(fixture.Tools);
        await fixture.BuildAsync(client);
        var events = await fixture.Runtime.RunAsync(fixture.Request(), Ct).ToListAsync(Ct);
        return new Outcome(events, ResultTexts(client));
    }

    private static Task Register<T>(InMemoryToolRegistry registry, T instance) where T : class
        => registry.RegisterAsync(instance, cancellationToken: Ct).AsTask();

    [Fact]
    public async Task ModelLoop_Success()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new() { ["city"] = "Porto" }), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallStarted,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        var started = DataOf(Single(outcome.Events, AgentRunEventType.ToolCallStarted));
        Assert.Equal("c1", started.GetProperty("toolCallId").GetString());
        Assert.Equal("GetWeather", started.GetProperty("toolName").GetString());
        var completed = DataOf(Single(outcome.Events, AgentRunEventType.ToolCallCompleted));
        Assert.Equal("c1", completed.GetProperty("toolCallId").GetString());
        Assert.False(completed.GetProperty("isError").GetBoolean());
        Assert.Equal("The weather in Porto is 20 degrees.", completed.GetProperty("result").GetString());
        Assert.Equal(["The weather in Porto is 20 degrees."], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_ACallAlreadyInProgress_GetsAnErrorResultInsteadOfNoAnswer()
    {
        var steps = new InMemoryRunStepIdempotencyStore();
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new() { ["city"] = "Porto" }), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharWeatherTool()), fixture =>
        {
            fixture.Steps = steps;
            steps.TryBeginAsync(new AgentRunId(fixture.RunId), "tool-call", "c1", Ct).AsTask().GetAwaiter().GetResult();
        });

        Assert.Equal(["Tool call already in progress for this run and idempotency key."], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_ToolNotVisible()
    {
        var client = new ScriptedChatClient(
            ToolCall("c1", "SecretOther", new() { ["topic"] = "Stanley" }), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolAuthorizationDenied,RunCompleted", Trace(outcome.Events));
        var denied = Single(outcome.Events, AgentRunEventType.ToolAuthorizationDenied);
        var data = DataOf(denied);
        Assert.Equal("tool_not_visible", data.GetProperty("reason").GetString());
        Assert.True(data.GetProperty("isError").GetBoolean());
        Assert.Equal("c1", data.GetProperty("toolCallId").GetString());
        Assert.Equal("SecretOther", data.GetProperty("toolName").GetString());
        Assert.Equal("Stanley", data.GetProperty("arguments").GetProperty("topic").GetString());
        Assert.Equal(["Tool 'SecretOther' is not enabled for agent 'Pipeline agent' in this run."], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_MissingRequiredParameter()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new()), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        var completed = Single(outcome.Events, AgentRunEventType.ToolCallCompleted);
        Assert.Equal(
            "Tool 'GetWeather' (c1) failed schema validation: missing required parameter(s) city.",
            completed.Message);
        var data = DataOf(completed);
        Assert.True(data.GetProperty("isError").GetBoolean());
        Assert.Equal("c1", data.GetProperty("toolCallId").GetString());
        Assert.Equal(["Schema validation failed: missing required parameter(s) city."], outcome.ModelResults);
        Assert.Equal("invalid_arguments", data.GetProperty("errorCode").GetString());
        Assert.False(data.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task ModelLoop_MissingRequiredParameter_CarriesNoHalfFilledLabel_AndAFilledOneWhenTheArgumentIsThere()
    {
        // The template stays on the event for the screen; the rendered label is absent when a placeholder has no value.
        var failing = await RunModelLoopAsync(
            new ScriptedChatClient(ToolCall("c1", "LabelledWeather", new()), Text("done")),
            r => Register(r, new CharLabelledTool()));
        var failed = DataOf(Single(failing.Events, AgentRunEventType.ToolCallCompleted));
        Assert.True(failed.GetProperty("isError").GetBoolean());
        Assert.Equal("Checking the weather in ${city}", failed.GetProperty("annotation").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("annotationText").ValueKind);

        var ok = await RunModelLoopAsync(
            new ScriptedChatClient(ToolCall("c1", "LabelledWeather", new() { ["city"] = "Porto" }), Text("done")),
            r => Register(r, new CharLabelledTool()));
        Assert.Equal("Checking the weather in Porto", DataOf(Single(ok.Events, AgentRunEventType.ToolCallStarted)).GetProperty("annotationText").GetString());
        Assert.Equal("Checking the weather in Porto", DataOf(Single(ok.Events, AgentRunEventType.ToolCallCompleted)).GetProperty("annotationText").GetString());
    }

    [Fact]
    public async Task ModelLoop_TypeMismatch()
    {
        var client = new ScriptedChatClient(
            ToolCall("c1", "add_numbers", new() { ["a"] = "one", ["b"] = 2 }), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharMathTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        var completed = Single(outcome.Events, AgentRunEventType.ToolCallCompleted);
        Assert.Equal(
            "Tool 'add_numbers' (c1) failed schema validation: a: expected integer but received string.",
            completed.Message);
        Assert.True(DataOf(completed).GetProperty("isError").GetBoolean());
        Assert.Equal(["Schema validation failed: a: expected integer but received string."], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_AuthorizationDenied()
    {
        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Denied("no way"));
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new() { ["city"] = "Porto" }), Text("done"));
        var outcome = await RunModelLoopAsync(
            client,
            r => Register(r, new CharWeatherTool()),
            f => f.Authorization = authorization.Object);

        Assert.Equal("ToolCallRequested,ToolAuthorizationDenied,RunCompleted", Trace(outcome.Events));
        var denied = Single(outcome.Events, AgentRunEventType.ToolAuthorizationDenied);
        Assert.Equal("no way", denied.Message);
        var data = DataOf(denied);
        Assert.Equal("no way", data.GetProperty("reason").GetString());
        Assert.Equal("c1", data.GetProperty("toolCallId").GetString());
        Assert.Equal(["Authorization denied: no way"], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_ApprovalPausesThenRuns()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new() { ["city"] = "Porto" }), Text("done"));
        var fixture = new Fixture();
        await Register(fixture.Tools, new CharApprovalTool());
        await fixture.BuildAsync(client);

        var paused = await fixture.Runtime.RunAsync(fixture.Request(), Ct).ToListAsync(Ct);
        Assert.Equal("ToolCallRequested,ApprovalRequested", Trace(paused));
        var approval = Single(paused, AgentRunEventType.ApprovalRequested);
        Assert.Equal("Tool 'GetWeather' (c1) requires manual approval.", approval.Message);
        var approvalData = DataOf(approval);
        Assert.Equal("c1", approvalData.GetProperty("toolCallId").GetString());
        Assert.Equal("GetWeather", approvalData.GetProperty("toolName").GetString());
        Assert.True(approvalData.GetProperty("requiresApproval").GetBoolean());

        var runId = paused[0].RunId;
        await fixture.Runtime.ApproveToolAsync(runId, string.Empty, "c1", decidedBy: "boss", cancellationToken: Ct);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: Ct).ToListAsync(Ct);

        Assert.Equal("ToolCallRequested,ToolCallStarted,ToolCallCompleted,RunCompleted", Trace(resumed));
        var started = DataOf(Single(resumed, AgentRunEventType.ToolCallStarted));
        Assert.Equal("boss", started.GetProperty("approvedBy").GetString());
        Assert.Equal(["Approved weather for Porto."], ResultTexts(client));
    }

    [Fact]
    public async Task ModelLoop_ApprovalRejected()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "GetWeather", new() { ["city"] = "Porto" }), Text("done"));
        var fixture = new Fixture();
        await Register(fixture.Tools, new CharApprovalTool());
        await fixture.BuildAsync(client);

        var paused = await fixture.Runtime.RunAsync(fixture.Request(), Ct).ToListAsync(Ct);
        var runId = paused[0].RunId;
        await fixture.Runtime.RejectToolAsync(runId, string.Empty, "c1", reason: "too risky", decidedBy: "boss", cancellationToken: Ct);
        var resumed = await fixture.Runtime.ResumeAsync(runId, string.Empty, cancellationToken: Ct).ToListAsync(Ct);

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(resumed));
        var completed = Single(resumed, AgentRunEventType.ToolCallCompleted);
        Assert.Equal("Tool call 'GetWeather' (c1) was rejected by the reviewer: too risky", completed.Message);
        var data = DataOf(completed);
        Assert.True(data.GetProperty("isError").GetBoolean());
        Assert.True(data.GetProperty("rejected").GetBoolean());
        Assert.Equal("too risky", data.GetProperty("reason").GetString());
        Assert.Equal("boss", data.GetProperty("decidedBy").GetString());
        Assert.Equal(["Tool call 'GetWeather' (c1) was rejected by the reviewer: too risky"], ResultTexts(client));
    }

    [Fact]
    public async Task ModelLoop_ToolThrows()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "explode"), Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharFailingTool()));

        Assert.Equal("ToolCallRequested,ToolCallStarted,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        var completed = Single(outcome.Events, AgentRunEventType.ToolCallCompleted);
        Assert.Equal("Tool 'explode' (c1) failed: boom", completed.Message);
        var data = DataOf(completed);
        Assert.True(data.GetProperty("isError").GetBoolean());
        Assert.Equal("boom", data.GetProperty("error").GetString());
        Assert.Equal(["Error: boom"], outcome.ModelResults);
    }

    [Fact]
    public async Task ModelLoop_ToolTimesOut()
    {
        var client = new ScriptedChatClient(ToolCall("c1", "hang_forever"), Text("done"));
        var outcome = await RunModelLoopAsync(
            client,
            r => Register(r, new CharHangingTool()),
            f => f.Limits = new RuntimeLimits(
                MaxExecutionDuration: TimeSpan.FromSeconds(5),
                MaxIndividualToolDuration: TimeSpan.FromMilliseconds(100)));

        Assert.Equal("ToolCallRequested,ToolCallStarted,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        var completed = Single(outcome.Events, AgentRunEventType.ToolCallCompleted);
        Assert.StartsWith("Tool 'hang_forever' (c1) failed:", completed.Message);
        Assert.True(DataOf(completed).GetProperty("isError").GetBoolean());
        var text = Assert.Single(outcome.ModelResults);
        Assert.StartsWith("Error: ", text);
    }

    [Fact]
    public async Task ModelLoop_LargeOutputIsMaterialised()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lari-characterization-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var client = new ScriptedChatClient(ToolCall("c1", "GetLargeOutput"), Text("done"));
            var outcome = await RunModelLoopAsync(
                client,
                r => Register(r, new Lari.AI.Runtime.Tests.Tools.Domain.LargeOutputTool()),
                f => f.Materializer = new DefaultToolOutputMaterializer(directory));

            Assert.Equal("ToolCallRequested,ToolCallStarted,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
            var text = Assert.Single(outcome.ModelResults);
            Assert.Contains("exceeded 200 lines", text, StringComparison.Ordinal);
            var data = DataOf(Single(outcome.Events, AgentRunEventType.ToolCallCompleted));
            Assert.Equal(text, data.GetProperty("result").GetString());
            Assert.False(data.GetProperty("isError").GetBoolean());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }


    [Fact]
    public async Task ModelLoop_WrongNestedType_IsRejectedBeforeApprovalIsRequested()
    {
        var client = new ScriptedChatClient(
            ToolCall("c1", "nested_approval", new() { ["filter"] = new Dictionary<string, object?> { ["Field"] = "f", ["Max"] = "x" } }),
            Text("done"));
        var outcome = await RunModelLoopAsync(client, r => Register(r, new CharNestedApprovalTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(outcome.Events));
        Assert.Equal(["Schema validation failed: filter.Max: expected integer but received string."], outcome.ModelResults);
    }

    public sealed record CharFilter(string Field, int Max);

    public sealed class CharNestedApprovalTool
    {
        [Description("Needs approval and takes a nested object.")]
        [LariTool("nested_approval", RequiresApproval = true)]
        public string Run(CharFilter filter) => filter.Field;
    }

    // --- deterministic plans ---

    private static async Task<(List<AgentRunEvent> Events, string Output)> RunPlanAsync(
        string input,
        Func<InMemoryToolRegistry, Task> register,
        Action<Fixture>? configure = null)
    {
        var fixture = new Fixture();
        configure?.Invoke(fixture);
        await register(fixture.Tools);
        await fixture.BuildAsync(new ScriptedChatClient(Text("unused")));
        var request = new AgentRunRequest(fixture.Agent.Id, input)
        {
            TenantId = string.Empty,
            ExecutionMode = AgentRunExecutionMode.Deterministic
        };
        var events = await fixture.Runtime.RunAsync(request, Ct).ToListAsync(Ct);
        var output = string.Concat(events.Where(e => e.Type == AgentRunEventType.OutputDeltaProduced).Select(e => e.Message));
        // The deterministic loop echoes the last tool output behind a fixed prefix.
        return (events, output.StartsWith("Echo: ", StringComparison.Ordinal) ? output["Echo: ".Length..] : output);
    }

    [Fact]
    public async Task Plan_Success()
    {
        var (events, output) = await RunPlanAsync(
            """tool-seq:GetWeather|{"city":"Porto"}""", r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        var data = DataOf(Single(events, AgentRunEventType.ToolCallCompleted));
        Assert.Equal("GetWeather", data.GetProperty("toolUseId").GetString());
        Assert.Equal("GetWeather", data.GetProperty("toolName").GetString());
        Assert.False(data.GetProperty("isError").GetBoolean());
        Assert.Equal("The weather in Porto is 20 degrees.", output);
    }

    [Fact]
    public async Task Plan_MalformedArguments()
    {
        var (events, output) = await RunPlanAsync(
            "tool-seq:GetWeather|{not json", r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        Assert.True(DataOf(Single(events, AgentRunEventType.ToolCallCompleted)).GetProperty("isError").GetBoolean());
        Assert.StartsWith("Tool arguments for 'GetWeather' are not a JSON object: ", output);
    }

    [Fact]
    public async Task Plan_ApprovalRequiredIsAnErrorResult()
    {
        var (events, output) = await RunPlanAsync(
            """tool-seq:GetWeather|{"city":"Porto"}""", r => Register(r, new CharApprovalTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        Assert.True(DataOf(Single(events, AgentRunEventType.ToolCallCompleted)).GetProperty("isError").GetBoolean());
        Assert.Equal(
            "Tool 'GetWeather' requires human approval and cannot run in a deterministic plan. Use the model approval workflow.",
            output);
    }

    [Fact]
    public async Task Plan_Denied()
    {
        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ToolAuthorizationDecision.Denied("no way"));

        var (events, output) = await RunPlanAsync(
            """tool-seq:GetWeather|{"city":"Porto"}""",
            r => Register(r, new CharWeatherTool()),
            f => f.Authorization = authorization.Object);

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        Assert.True(DataOf(Single(events, AgentRunEventType.ToolCallCompleted)).GetProperty("isError").GetBoolean());
        Assert.Equal("no way", output);
    }

    [Fact]
    public async Task Plan_ToolThrows()
    {
        var (events, _) = await RunPlanAsync("tool-seq:explode", r => Register(r, new CharFailingTool()));

        // The tool's exception is rethrown by the plan path, so the run ends as failed and no result is reported.
        Assert.Equal("ToolCallRequested,RunFailed", Trace(events));
    }

    [Fact]
    public async Task Plan_UnknownToolIsAnErrorResult()
    {
        var (events, output) = await RunPlanAsync("tool-seq:nothing_here", r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        Assert.Equal("Tool 'nothing_here' is not enabled for agent 'Pipeline agent' in this run.", output);
    }

    [Fact]
    public async Task Plan_MissingRequiredParameter_IsRejectedBeforeTheToolRuns()
    {
        var (events, output) = await RunPlanAsync("tool-seq:GetWeather|{}", r => Register(r, new CharWeatherTool()));

        Assert.Equal("ToolCallRequested,ToolCallCompleted,RunCompleted", Trace(events));
        Assert.True(DataOf(Single(events, AgentRunEventType.ToolCallCompleted)).GetProperty("isError").GetBoolean());
        Assert.Equal("Schema validation failed: missing required parameter(s) city.", output);
    }
    public sealed class CharWeatherTool
    {
        [Description("Gets the weather for a city.")]
        [LariTool("GetWeather")]
        public string GetWeather(string city) => $"The weather in {city} is 20 degrees.";
    }

    public sealed class CharLabelledTool
    {
        [Description("Gets the weather for a city.")]
        [LariTool("LabelledWeather", Annotation = "Checking the weather in ${city}")]
        public string GetWeather(string city) => $"The weather in {city} is 20 degrees.";
    }

    public sealed class CharApprovalTool
    {
        [Description("Gets the weather for a city after approval.")]
        [LariTool("GetWeather", RequiresApproval = true)]
        public string GetWeather(string city) => $"Approved weather for {city}.";
    }

    public sealed class CharMathTool
    {
        [Description("Adds two integers.")]
        [LariTool("add_numbers")]
        public int Add(int a, int b) => a + b;
    }

    public sealed class CharFailingTool
    {
        [Description("Always throws.")]
        [LariTool("explode")]
        public async Task<string> ExplodeAsync()
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }
    }

    public sealed class CharHangingTool
    {
        [Description("Never returns until cancelled.")]
        [LariTool("hang_forever")]
        public async Task<string> HangAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return "unreachable";
        }
    }
}
