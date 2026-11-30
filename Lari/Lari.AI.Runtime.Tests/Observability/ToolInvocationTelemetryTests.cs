using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>
/// Every tool call of the run loop is counted once with an outcome, including the calls that never run, and a call
/// rejected by argument validation has an Error span that carries no argument value. The meter is process-wide, so the
/// tests use their own tool names and read only their own measurements.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class ToolInvocationTelemetryTests
{
    private const string Tenant = "tenant-1";
    private const string SecretArgument = "SECRET-ARGUMENT-VALUE";

    [Fact]
    public async Task ASchemaRejectedCall_CountsInvalidArguments_AndHasAnErrorSpanWithoutArgumentValues()
    {
        using var capture = new Capture();

        var events = await RunToolCallAsync("metric_add_invalid", new Dictionary<string, object?> { ["left"] = SecretArgument, ["right"] = 1 }, capture);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(1, capture.Count("metric_add_invalid", "invalid_arguments"));
        Assert.Equal(0, capture.Count("metric_add_invalid", "ok"));
        var span = Assert.Single(capture.ToolSpans, s => s.GetTagItem("lari.tool.name")?.ToString() == "metric_add_invalid");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal("invalid_arguments", span.GetTagItem("lari.error_code"));
        Assert.DoesNotContain(span.TagObjects, tag => tag.Value?.ToString()?.Contains(SecretArgument, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(span.Events, e => e.Tags.Any(tag => tag.Value?.ToString()?.Contains(SecretArgument, StringComparison.Ordinal) == true));
        Assert.DoesNotContain(SecretArgument, span.StatusDescription ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallThatRuns_CountsOkOnce_AndHasNoErrorStatus()
    {
        using var capture = new Capture();

        await RunToolCallAsync("metric_add_ok", new Dictionary<string, object?> { ["left"] = 1, ["right"] = 2 }, capture);

        Assert.Equal(1, capture.Count("metric_add_ok", "ok"));
        Assert.Equal(0, capture.Count("metric_add_ok", "invalid_arguments"));
        var span = Assert.Single(capture.ToolSpans, s => s.GetTagItem("lari.tool.name")?.ToString() == "metric_add_ok");
        Assert.NotEqual(ActivityStatusCode.Error, span.Status);
    }

    [Fact]
    public async Task AToolThatThrows_CountsError_AndTheSpanCarriesTheErrorCode()
    {
        using var capture = new Capture();

        await RunToolCallAsync("metric_boom", new Dictionary<string, object?>(), capture);

        Assert.Equal(1, capture.Count("metric_boom", "error"));
        var span = Assert.Single(capture.ToolSpans, s => s.GetTagItem("lari.tool.name")?.ToString() == "metric_boom");
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.NotNull(span.GetTagItem("lari.error_code"));
    }

    [Fact]
    public async Task ACallToAToolTheAgentCannotSee_CountsNotVisible_WithoutTakingALabelSlot()
    {
        using var capture = new Capture();
        var invented = $"invented_tool_{Guid.NewGuid():N}";

        var events = await RunToolCallAsync(invented, new Dictionary<string, object?>(), capture);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(1, capture.CountOutcome("not_visible", tool: ToolMetricLabels.Other));
        Assert.DoesNotContain(capture.Measurements, m => m.Tool == invented);
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("error")]
    [InlineData("invalid_arguments")]
    [InlineData("denied")]
    [InlineData("rejected")]
    [InlineData("limited")]
    [InlineData("not_visible")]
    public void RecordToolInvocation_EveryOutcomeOfTheVocabularyIsATaggedIncrement(string outcome)
    {
        using var capture = new Capture();
        var tool = $"metric_vocab_{outcome}";

        LariDiagnostics.RecordToolInvocation(tool, outcome);

        // A not_visible call never admits a new tool value, so it is folded; every other outcome keeps the tool name.
        var expectedTool = outcome == "not_visible" ? ToolMetricLabels.Other : tool;
        var measurement = Assert.Single(capture.Measurements, m => m.Outcome == outcome && m.Tool == expectedTool);
        Assert.Equal(1, measurement.Value);
    }

    [Fact]
    public void ToolLabels_AreCappedAndTheOverflowFoldsToOther()
    {
        var labels = new ToolMetricLabels(maxDistinctValues: 3);

        Assert.Equal("a", labels.Tool("a"));
        Assert.Equal("b", labels.Tool("b"));
        Assert.Equal("c", labels.Tool("c"));
        Assert.Equal(ToolMetricLabels.Other, labels.Tool("d"));
        Assert.Equal("a", labels.Tool("a"));
        Assert.Equal(ToolMetricLabels.Other, labels.Tool("e"));
    }

    [Fact]
    public void ToolLabels_AreNormalizedAndEmptyIsUnknown()
    {
        var labels = new ToolMetricLabels();

        Assert.Equal(ToolMetricLabels.Unknown, labels.Tool("  "));
        Assert.Equal("Bash_run_", labels.Tool("Bash run!"));
        Assert.Equal(64, ToolMetricLabels.Normalize(new string('x', 500)).Length);
    }

    [Fact]
    public void ToolLabels_AnInventedNameDoesNotTakeASlot()
    {
        var labels = new ToolMetricLabels(maxDistinctValues: 2);

        Assert.Equal(ToolMetricLabels.Other, labels.Tool("ghost", admitNew: false));
        Assert.Equal("real_one", labels.Tool("real_one"));
        Assert.Equal("real_two", labels.Tool("real_two"));
        Assert.Equal("real_one", labels.Tool("real_one", admitNew: false));
    }

    private static async Task<List<AgentRunEvent>> RunToolCallAsync(string toolName, Dictionary<string, object?> arguments, Capture capture)
    {
        var token = TestContext.Current.CancellationToken;
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new MetricTools(), cancellationToken: token);
        var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: token);
        var agent = AgentDefinitions.CreateDefault($"tool-metrics-{Guid.NewGuid():N}", "Tool metrics", tools: [.. tools]) with { TenantId = Tenant };
        var calls = 0;
        var chat = new Mock<IChatClient>();
        chat.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                var first = Interlocked.Increment(ref calls) == 1;
                var message = new ChatMessage(ChatRole.Assistant, first ? string.Empty : "Done.");
                if (first)
                {
                    message.Contents.Add(new FunctionCallContent("call-1", toolName, arguments));
                }

                return Stream(new ChatResponse(message) { FinishReason = first ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop });
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chat.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry));

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Start") { TenantId = Tenant, ExecutionMode = AgentRunExecutionMode.Model }, token))
        {
            events.Add(evt);
        }

        return events;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate { Role = message.Role, Contents = message.Contents, FinishReason = response.FinishReason };
        await Task.Yield();
    }

    private sealed record ToolMeasurement(string Tool, string Outcome, long Value);

    /// <summary>Collects the tool counter and the ToolCall spans while it lives.</summary>
    private sealed class Capture : IDisposable
    {
        private readonly MeterListener _meter = new();
        private readonly ActivityListener _spans;
        private readonly List<ToolMeasurement> _measurements = [];
        private readonly List<Activity> _toolSpans = [];

        public Capture()
        {
            LariDiagnostics.ToolLabels.Reset(); // the cap is process-wide: earlier tests may have filled it, and a new name would fold to "other"
            _meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.tool.invocations")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                var array = tags.ToArray();
                // Exactly the two bounded labels: tool and outcome. A run, user, tenant or argument label would show up here.
                Assert.Equal(["outcome", "tool"], array.Select(t => t.Key).Order(StringComparer.Ordinal).ToArray());
                var tool = array.Single(t => t.Key == "tool").Value?.ToString() ?? string.Empty;
                var outcome = array.Single(t => t.Key == "outcome").Value?.ToString() ?? string.Empty;
                lock (_measurements) _measurements.Add(new ToolMeasurement(tool, outcome, value));
            });
            _meter.Start();

            _spans = new ActivityListener
            {
                ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity =>
                {
                    if (activity.OperationName == "ToolCall")
                    {
                        lock (_toolSpans) _toolSpans.Add(activity);
                    }
                },
            };
            ActivitySource.AddActivityListener(_spans);
        }

        public IReadOnlyList<ToolMeasurement> Measurements
        {
            get
            {
                lock (_measurements) return [.. _measurements];
            }
        }

        public IReadOnlyList<Activity> ToolSpans
        {
            get
            {
                lock (_toolSpans) return [.. _toolSpans];
            }
        }

        public long Count(string tool, string outcome) => Measurements.Where(m => m.Tool == tool && m.Outcome == outcome).Sum(m => m.Value);

        public long CountOutcome(string outcome, string tool) => Count(tool, outcome);

        public void Dispose()
        {
            _meter.Dispose();
            _spans.Dispose();
        }
    }

    private sealed class MetricTools
    {
        [Description("Adds two integers (invalid arguments case).")]
        [ToolName("metric_add_invalid")]
        public int AddInvalid([Description("Left operand")] int left, [Description("Right operand")] int right) => left + right;

        [Description("Adds two integers (ok case).")]
        [ToolName("metric_add_ok")]
        public int AddOk([Description("Left operand")] int left, [Description("Right operand")] int right) => left + right;

        [Description("Always fails.")]
        [ToolName("metric_boom")]
        public int Boom() => throw new InvalidOperationException("boom");
    }
}
