using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>The per-hook time limit and the queue of the hook service, driven with fake executors.</summary>
public sealed class DefaultHookServiceQueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedExecutor(Func<HookAction, CancellationToken, Task> run) : IHookExecutor
    {
        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
            => run(action, cancellationToken);
    }

    private sealed class RecordingSink : IHookRunEventSink
    {
        public List<(AgentRunEventType Type, string Message)> Events { get; } = [];

        public ValueTask PublishAsync(AgentRunEventType type, string message, object data, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                Events.Add((type, message));
            }

            return ValueTask.CompletedTask;
        }
    }

    private static AgentHookDefinition Hook(string target, TimeSpan? timeout = null, bool? queued = null)
        => new(target, AgentRunEventType.ToolCallCompleted, new HookAction(HookActionType.ExecuteTool, target), true, null, timeout, queued);

    private static AgentExecutionContext Context(params AgentHookDefinition[] agentHooks)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "test", hooks: agentHooks);
        return new AgentExecutionContext(
            agent, new AgentRunRequest(agent.Id, "input") { TenantId = "tenant" }, AgentRunId.Create(), RuntimeLimits.Default);
    }

    private static AgentRunEvent Event() => new(AgentRunEventType.ToolCallCompleted, "done", DateTimeOffset.UtcNow) { AgentName = "agent" };

    [Fact]
    public void TheQueueSettings_AreReadFromConfiguration_AndStayOffWithoutThem()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Runtime:Hooks:QueueHooks"] = "true",
                ["Runtime:Hooks:QueueCapacity"] = "40",
                ["Runtime:Hooks:QueueTenantShare"] = "7"
            })
            .Build();

        var set = HookServiceOptions.FromConfiguration(configuration);
        var unset = HookServiceOptions.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.Equal((true, 40, (int?)7), (set.QueueHooks, set.QueueCapacity, set.QueueTenantShare));
        Assert.Equal((false, 1000, (int?)null), (unset.QueueHooks, unset.QueueCapacity, unset.QueueTenantShare));
    }

    [Fact]
    public async Task ASlowHook_IsCutAtItsOwnLimit_AndTheHooksAfterItStillRun()
    {
        var ran = new List<string>();
        var executor = new ScriptedExecutor(async (action, token) =>
        {
            if (action.Target == "slow")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            lock (ran)
            {
                ran.Add(action.Target);
            }
        });
        var service = new DefaultHookService(executor);
        var sink = new RecordingSink();

        await service.ProcessEventAsync(Context(Hook("slow", TimeSpan.FromMilliseconds(40)), Hook("after")), Event(), sink, Ct);

        Assert.Equal(["after"], ran);
        Assert.Contains(sink.Events, e => e.Type == AgentRunEventType.HookFailed && e.Message.Contains("time limit"));
        Assert.Contains(sink.Events, e => e.Type == AgentRunEventType.HookCompleted && e.Message.Contains("after"));
    }

    [Fact]
    public async Task TheDefaultHookTimeout_AppliesToAHookWithoutItsOwn()
    {
        var executor = new ScriptedExecutor((_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var service = new DefaultHookService(executor, options: new HookServiceOptions { DefaultHookTimeout = TimeSpan.FromMilliseconds(30) });
        var sink = new RecordingSink();

        await service.ProcessEventAsync(Context(Hook("a"), Hook("b")), Event(), sink, Ct);

        Assert.Equal(2, sink.Events.Count(e => e.Type == AgentRunEventType.HookFailed));
    }

    private sealed class LimitRecordingExecutor : IHookExecutor
    {
        public List<TimeSpan?> Limits { get; } = [];
        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        {
            Limits.Add(null);
            return Task.CompletedTask;
        }

        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, TimeSpan timeLimit, CancellationToken cancellationToken = default)
        {
            Limits.Add(timeLimit);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task TheExecutorIsToldTheTimeLimitOfTheHook()
    {
        var executor = new LimitRecordingExecutor();
        await using var service = new DefaultHookService(executor);

        await service.ProcessEventAsync(
            Context(Hook("own", TimeSpan.FromMinutes(2)), Hook("none"), Hook("queued") with { Queued = true }), Event(), null, Ct);
        await service.WaitForQueuedHooksAsync(Ct);

        Assert.Equal([TimeSpan.FromMinutes(2), null, TimeSpan.FromSeconds(30)], executor.Limits);
    }

    [Fact]
    public void ACommandHookRunsForTheLimitOfTheHook_NotForTheShorterDefaultOfTheExecutor()
    {
        var executor = new DefaultHookExecutor(Moq.Mock.Of<Lari.AI.Runtime.Tools.Pipeline.IToolCallPipeline>());
        var capped = new DefaultHookExecutor(Moq.Mock.Of<Lari.AI.Runtime.Tools.Pipeline.IToolCallPipeline>(), TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.FromSeconds(30), executor.CommandTimeoutFor(null));
        Assert.Equal(Timeout.InfiniteTimeSpan, executor.CommandTimeoutFor(TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromSeconds(5), capped.CommandTimeoutFor(TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task TheCallersCancellation_StillEndsThePass()
    {
        var executor = new ScriptedExecutor((_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var service = new DefaultHookService(executor);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ProcessEventAsync(Context(Hook("a", TimeSpan.FromMinutes(1))), Event(), null, cts.Token));
    }

    [Fact]
    public async Task AQueuedHook_DoesNotMakeTheEventWait_AndRunsInTheBackgroundInOrder()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        var executor = new ScriptedExecutor(async (action, _) =>
        {
            await release.Task;
            lock (ran)
            {
                ran.Add(action.Target);
            }
        });
        await using var service = new DefaultHookService(executor);
        var sink = new RecordingSink();

        await service.ProcessEventAsync(Context(Hook("first", queued: true), Hook("second", queued: true)), Event(), sink, Ct);

        Assert.Empty(ran); // the call returned while both hooks still wait
        Assert.Equal(2, service.PendingQueuedHooks);
        release.SetResult();
        await service.WaitForQueuedHooksAsync(Ct);
        Assert.Equal(["first", "second"], ran);
        Assert.Equal(2, sink.Events.Count(e => e.Type == AgentRunEventType.HookCompleted));
    }

    [Fact]
    public async Task AWaitedHook_StillRunsBeforeTheCallReturns_WhenQueuingIsOff()
    {
        var ran = new List<string>();
        var executor = new ScriptedExecutor((action, _) =>
        {
            ran.Add(action.Target);
            return Task.CompletedTask;
        });
        await using var service = new DefaultHookService(executor);

        await service.ProcessEventAsync(Context(Hook("waited"), Hook("explicit", queued: false)), Event(), null, Ct);

        Assert.Equal(["waited", "explicit"], ran);
    }

    [Fact]
    public async Task TheServiceDefault_QueuesHooksThatDoNotSay_AndAHookCanOptOut()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        var executor = new ScriptedExecutor(async (action, _) =>
        {
            if (action.Target == "queued")
            {
                await release.Task;
            }

            lock (ran)
            {
                ran.Add(action.Target);
            }
        });
        await using var service = new DefaultHookService(executor, options: new HookServiceOptions { QueueHooks = true });

        await service.ProcessEventAsync(Context(Hook("queued"), Hook("waited", queued: false)), Event(), null, Ct);

        Assert.Equal(["waited"], ran);
        release.SetResult();
        await service.WaitForQueuedHooksAsync(Ct);
        Assert.Equal(["waited", "queued"], ran);
    }

    [Fact]
    public async Task AQueuedSlowHook_IsCutAtItsLimit_AndTheNextQueuedHookRuns()
    {
        var ran = new List<string>();
        var executor = new ScriptedExecutor(async (action, token) =>
        {
            if (action.Target == "slow")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            lock (ran)
            {
                ran.Add(action.Target);
            }
        });
        await using var service = new DefaultHookService(executor);
        var sink = new RecordingSink();

        await service.ProcessEventAsync(
            Context(Hook("slow", TimeSpan.FromMilliseconds(30), queued: true), Hook("next", queued: true)), Event(), sink, Ct);
        await service.WaitForQueuedHooksAsync(Ct);

        Assert.Equal(["next"], ran);
        Assert.Contains(sink.Events, e => e.Type == AgentRunEventType.HookFailed);
    }

    [Fact]
    public async Task AFullQueue_DropsTheHookInsteadOfWaiting()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = 0;
        var executor = new ScriptedExecutor(async (_, _) =>
        {
            await release.Task;
            Interlocked.Increment(ref ran);
        });
        await using var service = new DefaultHookService(executor, options: new HookServiceOptions { QueueCapacity = 1 });
        var context = Context(Hook("h1", queued: true), Hook("h2", queued: true), Hook("h3", queued: true), Hook("h4", queued: true));

        await service.ProcessEventAsync(context, Event(), null, Ct);
        await Task.Delay(50, Ct); // the worker takes the first one out of the queue

        Assert.True(service.PendingQueuedHooks < 4); // at least one was dropped
        release.SetResult();
        await service.WaitForQueuedHooksAsync(Ct);
        Assert.Equal(0, service.PendingQueuedHooks);
        Assert.True(ran < 4);
    }

    [Fact]
    public async Task AFailingQueuedHook_IsReported_AndTheQueueKeepsWorking()
    {
        var ran = new List<string>();
        var executor = new ScriptedExecutor((action, _) =>
        {
            if (action.Target == "bad")
            {
                throw new InvalidOperationException("boom");
            }

            lock (ran)
            {
                ran.Add(action.Target);
            }

            return Task.CompletedTask;
        });
        await using var service = new DefaultHookService(executor);
        var sink = new RecordingSink();

        await service.ProcessEventAsync(Context(Hook("bad", queued: true), Hook("good", queued: true)), Event(), sink, Ct);
        await service.WaitForQueuedHooksAsync(Ct);

        Assert.Equal(["good"], ran);
        Assert.Contains(sink.Events, e => e.Type == AgentRunEventType.HookFailed);
    }

    [Fact]
    public void ACapacityBelowOne_IsRefused()
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new DefaultHookService(new ScriptedExecutor((_, _) => Task.CompletedTask), options: new HookServiceOptions { QueueCapacity = 0 }));
}
