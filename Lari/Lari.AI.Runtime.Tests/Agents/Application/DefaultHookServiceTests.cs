using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class DefaultHookServiceTests
{
    private sealed class RecordingExecutor : IHookExecutor
    {
        public List<string> Targets { get; } = [];

        public Task ExecuteAsync(
            HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        {
            Targets.Add(action.Target);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger : ILogger<DefaultHookService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private static AgentHookDefinition Hook(
        string target, string? condition = null, AgentRunEventType type = AgentRunEventType.ToolCallCompleted, bool enabled = true)
        => new(target, type, new HookAction(HookActionType.ExecuteTool, target), enabled, condition);

    private static AgentExecutionContext Context(params AgentHookDefinition[] agentHooks)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "test", hooks: agentHooks);
        return new AgentExecutionContext(
            agent, new AgentRunRequest(agent.Id, "input") { TenantId = "tenant" }, AgentRunId.Create(), RuntimeLimits.Default);
    }

    private static AgentRunEvent Event(string message, AgentRunEventType type = AgentRunEventType.ToolCallCompleted)
        => new(type, message, DateTimeOffset.UtcNow) { AgentName = "agent" };

    [Fact]
    public async Task ConditionFiltersTheEvent_CaseInsensitively()
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        var context = Context(Hook("on-timeout", "message contains 'timeout'"));

        await service.ProcessEventAsync(context, Event("Request Timeout"), TestContext.Current.CancellationToken);
        await service.ProcessEventAsync(context, Event("all good"), TestContext.Current.CancellationToken);

        Assert.Equal(["on-timeout"], executor.Targets);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyCondition_RunsForEveryEventOfItsType(string? condition)
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        var context = Context(Hook("always", condition), Hook("other-type", condition, AgentRunEventType.RunFailed));

        await service.ProcessEventAsync(context, Event("x"), TestContext.Current.CancellationToken);
        await service.ProcessEventAsync(context, Event("y"), TestContext.Current.CancellationToken);

        Assert.Equal(["always", "always"], executor.Targets);
    }

    [Fact]
    public async Task GlobalHooksRunBeforeAgentHooks_AndBothAreFiltered()
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        service.RegisterGlobalHook(Hook("global-match", "agent == 'agent'"));
        service.RegisterGlobalHook(Hook("global-skip", "agent == 'nobody'"));
        service.RegisterGlobalHook(Hook("global-disabled", enabled: false));
        var context = Context(Hook("agent-match", "message startswith 'tool'"), Hook("agent-skip", "message == 'nope'"));

        await service.ProcessEventAsync(context, Event("Tool done"), TestContext.Current.CancellationToken);

        Assert.Equal(["global-match", "agent-match"], executor.Targets);
    }

    [Fact]
    public void RegisterGlobalHook_WithAnInvalidCondition_Throws()
    {
        var service = new DefaultHookService(new RecordingExecutor());

        var ex = Assert.Throws<ArgumentException>(() => service.RegisterGlobalHook(Hook("bad", "color == 'red'")));

        Assert.Contains("bad", ex.Message);
        Assert.Contains("unknown field", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentHookWithAPersistedInvalidCondition_FailsClosed_AndOthersStillRun()
    {
        var executor = new RecordingExecutor();
        var logger = new RecordingLogger();
        var service = new DefaultHookService(executor, logger);
        var context = Context(
            Hook("broken", "message like 'x'"),
            Hook("healthy", "message contains 'x'"),
            Hook("unfiltered"));

        await service.ProcessEventAsync(context, Event("x marks it"), TestContext.Current.CancellationToken);

        Assert.Equal(["healthy", "unfiltered"], executor.Targets);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("broken", warning.Message);
        Assert.Contains("unknown operator", warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManyDistinctConditions_StayCorrectPastTheCacheBound()
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        var hooks = Enumerable.Range(0, 300)
            .Select(i => Hook($"h{i}", $"message == 'm{i}'"))
            .ToArray();
        var context = Context(hooks);

        await service.ProcessEventAsync(context, Event("m299"), TestContext.Current.CancellationToken);
        await service.ProcessEventAsync(context, Event("m0"), TestContext.Current.CancellationToken);

        Assert.Equal(["h299", "h0"], executor.Targets);
    }

    private sealed class FailingFirstExecutor : IHookExecutor
    {
        public List<string> Targets { get; } = [];

        public Task ExecuteAsync(
            HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        {
            Targets.Add(action.Target);
            return action.Target == "broken"
                ? Task.FromException(new InvalidOperationException("refused"))
                : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AFailingHookIsLoggedAndSkippedSoTheOtherHooksStillRun()
    {
        var executor = new FailingFirstExecutor();
        var logger = new RecordingLogger();
        var service = new DefaultHookService(executor, logger);
        var context = Context(Hook("broken"), Hook("healthy"));

        await service.ProcessEventAsync(context, Event("m"), TestContext.Current.CancellationToken);

        Assert.Equal(["broken", "healthy"], executor.Targets);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("broken"));
    }

    private sealed class RecordingSink : IHookRunEventSink
    {
        public List<(AgentRunEventType Type, string Message, string Json)> Events { get; } = [];

        public ValueTask PublishAsync(AgentRunEventType type, string message, object data, CancellationToken cancellationToken = default)
        {
            Events.Add((type, message, System.Text.Json.JsonSerializer.Serialize(data)));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedExecutor(Func<HookAction, Task> run) : IHookExecutor
    {
        public Task ExecuteAsync(
            HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
            => run(action);
    }

    private sealed class ThrowingSink : IHookRunEventSink
    {
        public ValueTask PublishAsync(AgentRunEventType type, string message, object data, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("bus down");
    }

    private static System.Text.Json.JsonElement Data(string json) => System.Text.Json.JsonDocument.Parse(json).RootElement;

    [Fact]
    public async Task AFailedCommandHook_LogsOnlyTheFirstSentence_NotTheErrorOutput()
    {
        var logger = new RecordingLogger();
        var service = new DefaultHookService(
            new ScriptedExecutor(_ => Task.FromException(new InvalidOperationException(
                "Hook command failed with exit code 3. password=hunter2\nsecond line of stderr " + new string('x', 400)))),
            logger);
        var hook = new AgentHookDefinition(
            "cmd", AgentRunEventType.ToolCallCompleted, new HookAction(HookActionType.BashCommand, "do-it"), true, null);

        await service.ProcessEventAsync(Context(hook), Event("m"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("exit code 3", entry.Message);
        Assert.DoesNotContain("hunter2", entry.Message);
        Assert.DoesNotContain("second line", entry.Message);
        Assert.DoesNotContain("\n", entry.Message);
        Assert.True(entry.Message.Length < 300);
    }

    [Fact]
    public async Task AFailedToolHook_LogsARedactedAndClippedReasonOnOneLine()
    {
        var logger = new RecordingLogger();
        var service = new DefaultHookService(
            new ScriptedExecutor(_ => Task.FromException(new InvalidOperationException(
                "tool refused\nline two " + new string('y', 900)))),
            logger);

        await service.ProcessEventAsync(Context(Hook("broken")), Event("m"), TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain("\n", entry.Message);
        Assert.True(entry.Message.Length < 450);
    }

    [Fact]
    public async Task ASuccessfulHook_ReportsStartedThenCompleted_WithoutArgumentsOrCommandText()
    {
        var service = new DefaultHookService(new RecordingExecutor());
        var sink = new RecordingSink();
        var hook = new AgentHookDefinition(
            "notify", AgentRunEventType.ToolCallCompleted,
            new HookAction(HookActionType.ExecuteTool, "notify_tool", new Dictionary<string, object> { ["api_key"] = "super-secret-value" }));

        await service.ProcessEventAsync(Context(hook), Event("done"), sink, TestContext.Current.CancellationToken);

        Assert.Equal([AgentRunEventType.HookStarted, AgentRunEventType.HookCompleted], sink.Events.Select(e => e.Type));
        var completed = Data(sink.Events[1].Json);
        Assert.Equal("notify", completed.GetProperty("hookName").GetString());
        Assert.Equal("agent", completed.GetProperty("scope").GetString());
        Assert.Equal("ToolCallCompleted", completed.GetProperty("triggerEventType").GetString());
        Assert.Equal("ExecuteTool", completed.GetProperty("actionType").GetString());
        Assert.Equal("notify_tool", completed.GetProperty("target").GetString());
        Assert.Equal("completed", completed.GetProperty("outcome").GetString());
        Assert.True(completed.GetProperty("durationMs").GetInt64() >= 0);
        Assert.DoesNotContain(sink.Events, e => e.Json.Contains("super-secret-value") || e.Message.Contains("super-secret-value"));
    }

    [Fact]
    public async Task AFailingHook_ReportsHookFailedWithARedactedClippedError_AndTheNextHookStillRuns()
    {
        var executor = new ScriptedExecutor(action => action.Target == "broken"
            ? Task.FromException(new InvalidOperationException("denied token=abc123secretvalue " + new string('x', 400)))
            : Task.CompletedTask);
        var service = new DefaultHookService(executor);
        var sink = new RecordingSink();
        var context = Context(Hook("broken"), Hook("healthy"));

        await service.ProcessEventAsync(context, Event("m"), sink, TestContext.Current.CancellationToken);

        Assert.Equal(
            [AgentRunEventType.HookStarted, AgentRunEventType.HookFailed, AgentRunEventType.HookStarted, AgentRunEventType.HookCompleted],
            sink.Events.Select(e => e.Type));
        var failed = Data(sink.Events[1].Json);
        Assert.Equal("failed", failed.GetProperty("outcome").GetString());
        var error = failed.GetProperty("error").GetString()!;
        Assert.DoesNotContain("abc123secretvalue", error);
        Assert.True(error.Length <= 200);
    }

    [Fact]
    public async Task ACommandHookFailure_ShowsOnlyTheFirstSentence_NotTheCommandsErrorOutput()
    {
        var executor = new ScriptedExecutor(_ => Task.FromException(
            new InvalidOperationException("Hook command failed with exit code 3. password leaked in stderr")));
        var service = new DefaultHookService(executor);
        var sink = new RecordingSink();
        var hook = new AgentHookDefinition(
            "cmd", AgentRunEventType.RunCompleted, new HookAction(HookActionType.BashCommand, "backup"));

        await service.ProcessEventAsync(Context(hook), Event("m", AgentRunEventType.RunCompleted), sink, TestContext.Current.CancellationToken);

        var failed = Data(sink.Events[1].Json);
        Assert.Equal("Hook command failed with exit code 3.", failed.GetProperty("error").GetString());
        Assert.DoesNotContain(sink.Events, e => e.Json.Contains("stderr") || e.Message.Contains("stderr"));
    }

    [Fact]
    public async Task ACancelledHook_IsReportedFailedAsCancelled_ThenTheCancellationStillEndsThePass()
    {
        var executor = new ScriptedExecutor(_ => Task.FromCanceled(new CancellationToken(true)));
        var service = new DefaultHookService(executor);
        var sink = new RecordingSink();
        var context = Context(Hook("slow"), Hook("never-reached"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ProcessEventAsync(context, Event("m"), sink, TestContext.Current.CancellationToken));

        Assert.Equal([AgentRunEventType.HookStarted, AgentRunEventType.HookFailed], sink.Events.Select(e => e.Type));
        Assert.Equal("cancelled", Data(sink.Events[1].Json).GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData(AgentRunEventType.HookStarted)]
    [InlineData(AgentRunEventType.HookCompleted)]
    [InlineData(AgentRunEventType.HookFailed)]
    public async Task HookEvents_NeverTriggerHooks_EvenWhenAHookIsBoundToThem(AgentRunEventType hookEventType)
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        var sink = new RecordingSink();
        service.RegisterGlobalHook(Hook("self", type: hookEventType));
        var context = Context(Hook("agent-self", type: hookEventType));

        await service.ProcessEventAsync(context, Event("hook", hookEventType), sink, TestContext.Current.CancellationToken);

        Assert.Empty(executor.Targets);
        Assert.Empty(sink.Events);
    }

    [Fact]
    public async Task ASinkThatThrows_DoesNotChangeTheHooksResult()
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);
        var context = Context(Hook("a"), Hook("b"));

        await service.ProcessEventAsync(context, Event("m"), new ThrowingSink(), TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b"], executor.Targets);
    }

    [Fact]
    public async Task WithoutASink_HooksRunAsBefore()
    {
        var executor = new RecordingExecutor();
        var service = new DefaultHookService(executor);

        await service.ProcessEventAsync(Context(Hook("a")), Event("m"), TestContext.Current.CancellationToken);

        Assert.Equal(["a"], executor.Targets);
    }

    [Fact]
    public async Task EachHookExecutionIsCountedByOutcomeAndAction()
    {
        var recorded = new List<(string? Outcome, string? Action, long Value)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "lari.hook.executions") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            string? outcome = null, action = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome") outcome = tag.Value?.ToString();
                if (tag.Key == "action") action = tag.Value?.ToString();
            }
            lock (recorded) recorded.Add((outcome, action, value));
        });
        listener.Start();
        var service = new DefaultHookService(new ScriptedExecutor(a => a.Target == "bad"
            ? Task.FromException(new InvalidOperationException("no"))
            : Task.CompletedTask));
        var context = Context(Hook("ok"), Hook("bad"));

        await service.ProcessEventAsync(context, Event("m"), new RecordingSink(), TestContext.Current.CancellationToken);

        lock (recorded)
        {
            Assert.Contains(("completed", "ExecuteTool", 1L), recorded);
            Assert.Contains(("failed", "ExecuteTool", 1L), recorded);
        }
    }
}
