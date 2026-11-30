using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The runtime's spans form one tree per run (the run, under it the model calls, the tool calls and the delegations, and the
/// child run under its delegation), and the budget metric counts alerts and stops by outcome. Runs in a collection of its own
/// because the meter is process-wide.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class RuntimeTelemetryTests
{
    private const string Tenant = "tenant-1";
    private const string DelegatedTask = "SECRET-TASK-TEXT summarise the quarter";

    [Fact]
    public async Task OneRunWithAToolCallAndADelegation_IsOneTraceWithTheRunAsParentOfEveryStep()
    {
        var token = TestContext.Current.CancellationToken;
        var captured = new List<Activity>();
        using var modelSource = new ActivitySource("Lari.AI.Runtime.Tests.ModelCalls");
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is LariDiagnostics.ServiceName or "Lari.AI.Runtime.Tests.ModelCalls",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (captured) captured.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new AddTool(), cancellationToken: token);
        var add = (await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: token)).Single(tool => tool.Name == "add");
        var child = AgentDefinitions.CreateDefault("specialist", "Specialist") with { TenantId = Tenant };
        var parent = AgentDefinitions.CreateDefault("orchestrator", "Orchestrator", tools: [add], delegationTargets: [child.Id]) with { TenantId = Tenant };

        var calls = 0;
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                // Order of the model calls: the parent asks for the tool and the delegation, the child answers, the parent answers.
                var call = Interlocked.Increment(ref calls);
                if (call == 1)
                {
                    var message = new ChatMessage(ChatRole.Assistant, string.Empty);
                    message.Contents.Add(new FunctionCallContent("call-add", "add", new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 }));
                    message.Contents.Add(new FunctionCallContent("call-delegate", "delegate_to_specialist", new Dictionary<string, object?> { ["task"] = DelegatedTask }));
                    return ModelCall(modelSource, new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls });
                }

                return ModelCall(modelSource, new ChatResponse(new ChatMessage(ChatRole.Assistant, call == 2 ? "Child answer." : "Done.")));
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, child]),
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        var events = await runtime.RunAsync(
                new AgentRunRequest(parent.Id, "Start") { TenantId = Tenant, ExecutionMode = AgentRunExecutionMode.Model }, token)
            .ToListAsync(cancellationToken: token);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == events[0].RunId);
        var parentRunId = events[0].RunId.Value.ToString();
        Activity[] spans;
        lock (captured) spans = [.. captured];

        var runs = spans.Where(span => span.OperationName == "AgentRun").ToList();
        var root = runs.Single(span => span.GetTagItem("lari.run.id")?.ToString() == parentRunId);
        var childRun = runs.Single(span => span != root);
        var tool = spans.Single(span => span.OperationName == "ToolCall");
        var delegation = spans.Single(span => span.OperationName == "AgentDelegation");

        // One trace, one root.
        Assert.All(spans, span => Assert.Equal(root.TraceId, span.TraceId));
        Assert.Equal(default, root.ParentSpanId);
        Assert.Equal(root.SpanId, tool.ParentSpanId);
        Assert.Equal(root.SpanId, delegation.ParentSpanId);
        Assert.Equal(delegation.SpanId, childRun.ParentSpanId);

        // Every model request has a chat span under the run that made it, and the provider's own spans (HTTP calls) are under that chat span.
        var chatSpans = spans.Where(span => span.Source.Name == LariDiagnostics.ServiceName && span.OperationName.StartsWith("chat ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, chatSpans.Count);
        Assert.Equal(2, chatSpans.Count(span => span.ParentSpanId == root.SpanId));
        Assert.Single(chatSpans, span => span.ParentSpanId == childRun.SpanId);
        var modelCalls = spans.Where(span => span.Source.Name == "Lari.AI.Runtime.Tests.ModelCalls").ToList();
        Assert.Equal(3, modelCalls.Count);
        Assert.All(modelCalls, call => Assert.Contains(chatSpans, chat => chat.SpanId == call.ParentSpanId));

        // The delegation span carries the ids of both runs, and nothing of the task.
        Assert.Equal(parentRunId, delegation.GetTagItem("lari.run.parent_id"));
        Assert.Equal(childRun.GetTagItem("lari.run.id"), delegation.GetTagItem("lari.run.child_id"));
        Assert.Equal(child.Id.Value.ToString(), delegation.GetTagItem("lari.delegation.target_agent_id"));
        Assert.All(spans, span =>
            Assert.DoesNotContain(span.Tags, tag => tag.Value?.Contains("SECRET-TASK-TEXT", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task AConsumerSpanDoesNotTakeOverTheRunsSteps()
    {
        var token = TestContext.Current.CancellationToken;
        var captured = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (captured) captured.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var consumerSource = new ActivitySource("Lari.AI.Runtime.Tests.Consumer");
        using var consumerListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Lari.AI.Runtime.Tests.Consumer",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(consumerListener);

        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new AddTool(), cancellationToken: token);
        var add = (await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: token)).Single(tool => tool.Name == "add");
        var agent = AgentDefinitions.CreateDefault("solo", "Solo", tools: [add]) with { TenantId = Tenant };
        var calls = 0;
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var message = new ChatMessage(ChatRole.Assistant, Interlocked.Increment(ref calls) == 1 ? string.Empty : "Done.");
                if (calls == 1)
                {
                    message.Contents.Add(new FunctionCallContent("call-add", "add", new Dictionary<string, object?> { ["left"] = 1, ["right"] = 1 }));
                }

                return ModelCall(null, new ChatResponse(message) { FinishReason = calls == 1 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop });
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        // The consumer's own span (a request, say) is current while it reads the stream: the run starts under it, and the
        // steps of the run must still be children of the run and not of the consumer.
        using var consumer = consumerSource.StartActivity("consumer");
        Assert.NotNull(consumer);
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Start") { TenantId = Tenant, ExecutionMode = AgentRunExecutionMode.Model }, token))
        {
            events.Add(evt);
        }

        Activity[] spans;
        lock (captured) spans = [.. captured];
        var root = spans.Single(span => span.OperationName == "AgentRun");
        var tool = spans.Single(span => span.OperationName == "ToolCall");
        Assert.Equal(consumer.SpanId, root.ParentSpanId);
        Assert.Equal(root.SpanId, tool.ParentSpanId);
        Assert.Equal(root.TraceId, tool.TraceId);
    }

    [Fact]
    public async Task ABudgetAlertIncrementsTheBudgetMetricWithTheAlertOutcome()
    {
        var token = TestContext.Current.CancellationToken;
        using var counts = new BudgetCounts();
        var (runtime, agent) = await BudgetRuntimeAsync(sessionCost: 85m, limit: 100, alertThreshold: 0.8m, token);

        var events = await runtime.RunAsync(NewRequest(agent, "Hello"), token).ToListAsync(cancellationToken: token);

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetAlert);
        Assert.Equal(1, counts.Get("alert"));
        Assert.Equal(0, counts.Get("exceeded"));
    }

    [Fact]
    public async Task ABudgetThatIsExceededBeforeTheRunStartsIncrementsTheMetricOnce()
    {
        var token = TestContext.Current.CancellationToken;
        using var counts = new BudgetCounts();
        var (runtime, agent) = await BudgetRuntimeAsync(sessionCost: 150m, limit: 100, alertThreshold: null, token);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
            await runtime.RunAsync(NewRequest(agent, "Hello"), token).ToListAsync(cancellationToken: token));

        Assert.Equal(LariErrorCategory.BudgetExceeded, error.Category);
        Assert.Equal(1, counts.Get("exceeded"));
        Assert.Equal(0, counts.Get("alert"));
    }

    [Fact]
    public async Task ABudgetThatStopsTheRunMidLoopIncrementsTheMetricOnce()
    {
        var token = TestContext.Current.CancellationToken;
        using var counts = new BudgetCounts();
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        await budgetStore.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 10, Period: BudgetPeriod.Monthly), token);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(TextClient().Object),
            sessionStore: sessionStore,
            runStore: new InMemoryRunStore(),
            budgetService: new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore()));

        var events = await runtime.RunAsync(NewRequest(agent, new string('x', 2_000)), token).ToListAsync(cancellationToken: token);

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Equal(1, counts.Get("exceeded"));
        Assert.Equal(0, counts.Get("alert"));
    }

    private static AgentRunRequest NewRequest(AgentDefinition agent, string input)
        => new(agent.Id, input) { TenantId = Tenant, UserId = "user-1", RunId = Guid.CreateVersion7() };

    private static async Task<(InMemoryAgentRuntime Runtime, AgentDefinition Agent)> BudgetRuntimeAsync(
        decimal sessionCost, decimal limit, decimal? alertThreshold, CancellationToken token)
    {
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        await budgetStore.UpsertAsync(
            alertThreshold is { } threshold
                ? new LariBudget(Guid.CreateVersion7(), Tenant, Limit: limit, AlertThreshold: threshold, Period: BudgetPeriod.Monthly)
                : new LariBudget(Guid.CreateVersion7(), Tenant, Limit: limit, Period: BudgetPeriod.Monthly),
            token);
        var ledger = new InMemoryEmbeddingUsageStore();
        await ledger.RecordAsync(
            new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 0, UserId: "user-1", Cost: sessionCost, Currency: "USD", Timestamp: DateTimeOffset.UtcNow), token);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(TextClient().Object),
            sessionStore: sessionStore,
            runStore: new InMemoryRunStore(),
            budgetService: new BudgetService(budgetStore, ledger));
        return (runtime, agent);
    }

    private static Mock<IChatClient> TextClient()
    {
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() => ModelCall(null, new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));
        return chat;
    }

    /// <summary>
    /// Plays the model client wrapper of the host: the span of a model call starts when the stream is first read, under the
    /// current activity of whoever reads it.
    /// </summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> ModelCall(ActivitySource? source, ChatResponse response)
    {
        using var span = source?.StartActivity("chat");
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }

    /// <summary>Sums the measurements of the budget metric by outcome; it is the only subscriber to the process-wide meter in this collection.</summary>
    private sealed class BudgetCounts : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Dictionary<string, long> _counts = [];

        public BudgetCounts()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.budget.outcomes")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
            {
                var outcome = tags.ToArray().Single(tag => tag.Key == "outcome").Value?.ToString() ?? string.Empty;
                Assert.Single(tags.ToArray());
                lock (_counts) _counts[outcome] = _counts.GetValueOrDefault(outcome) + measurement;
            });
            _listener.Start();
        }

        public long Get(string outcome)
        {
            lock (_counts) return _counts.GetValueOrDefault(outcome);
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class AddTool
    {
        [Description("Adds two integers.")]
        [ToolName("add")]
        public int Add([Description("Left operand")] int left, [Description("Right operand")] int right) => left + right;
    }
}

/// <summary>Tests that read the process-wide runtime meter do not run beside other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class RuntimeTelemetryCollection
{
    public const string Name = "Runtime telemetry (process-wide meter)";
}
