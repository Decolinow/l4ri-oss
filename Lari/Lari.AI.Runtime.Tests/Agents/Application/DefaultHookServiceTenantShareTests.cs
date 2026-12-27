using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>The per-tenant share of the hook queue: a noisy tenant cannot fill the queue or run its whole backlog first.</summary>
public sealed class DefaultHookServiceTenantShareTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedExecutor(Func<HookAction, Task> run) : IHookExecutor
    {
        public Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
            => run(action);
    }

    private static AgentHookDefinition Hook(string target)
        => new(target, AgentRunEventType.ToolCallCompleted, new HookAction(HookActionType.ExecuteTool, target), true, null, null, true);

    private static AgentExecutionContext Context(string tenant, params AgentHookDefinition[] hooks)
    {
        var agent = AgentDefinitions.CreateDefault("agent", "test", hooks: hooks);
        return new AgentExecutionContext(
            agent, new AgentRunRequest(agent.Id, "input") { TenantId = tenant }, AgentRunId.Create(), RuntimeLimits.Default);
    }

    private static AgentRunEvent Event() => new(AgentRunEventType.ToolCallCompleted, "done", DateTimeOffset.UtcNow) { AgentName = "agent" };

    private static Task Send(DefaultHookService service, string tenant, params string[] targets)
        => service.ProcessEventAsync(Context(tenant, targets.Select(Hook).ToArray()), Event(), null, Ct);

    private sealed class Gate
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Ran { get; } = [];

        public IHookExecutor Executor => new ScriptedExecutor(async action =>
        {
            _firstStarted.TrySetResult();
            await _release.Task;
            lock (Ran)
            {
                Ran.Add(action.Target);
            }
        });

        public Task FirstStarted => _firstStarted.Task;

        public void Release() => _release.SetResult();
    }

    [Fact]
    public async Task ANoisyTenant_CannotFillTheQueue_SoAnotherTenantsHooksAreStillQueued()
    {
        var gate = new Gate();
        // Capacity 8, default share 2.
        await using var service = new DefaultHookService(gate.Executor, options: new HookServiceOptions { QueueCapacity = 8 });
        await Send(service, "noisy", "n0");
        await gate.FirstStarted.WaitAsync(Ct); // n0 runs; the queue is empty

        await Send(service, "noisy", "n1", "n2", "n3", "n4", "n5", "n6", "n7", "n8");
        await Send(service, "quiet", "q1", "q2");

        gate.Release();
        await service.WaitForQueuedHooksAsync(Ct);

        Assert.Contains("q1", gate.Ran);
        Assert.Contains("q2", gate.Ran);
        Assert.Equal(2, gate.Ran.Count(name => name.StartsWith('n') && name != "n0")); // only the share of the noisy tenant was kept
    }

    [Fact]
    public async Task TheDefaultShare_IsAQuarterOfTheCapacity_AndAtLeastOne()
    {
        var gate = new Gate();
        await using var service = new DefaultHookService(gate.Executor, options: new HookServiceOptions { QueueCapacity = 40 });
        await Send(service, "t", "run");
        await gate.FirstStarted.WaitAsync(Ct);

        await Send(service, "t", Enumerable.Range(0, 15).Select(i => $"h{i}").ToArray());
        Assert.Equal(1 + 10, service.PendingQueuedHooks); // the running one and 10 queued

        gate.Release();
        await service.WaitForQueuedHooksAsync(Ct);
    }

    [Fact]
    public async Task AnExplicitShare_IsUsed_AndAValueAboveTheCapacityIsTheCapacity()
    {
        var gate = new Gate();
        await using var service = new DefaultHookService(gate.Executor, options: new HookServiceOptions { QueueCapacity = 5, QueueTenantShare = 100 });
        await Send(service, "t", "run");
        await gate.FirstStarted.WaitAsync(Ct);

        await Send(service, "t", "a", "b", "c", "d", "e", "f", "g");
        Assert.Equal(1 + 5, service.PendingQueuedHooks);

        gate.Release();
        await service.WaitForQueuedHooksAsync(Ct);
    }

    [Fact]
    public async Task Tenants_AreServedInTurn_NotOneBacklogAfterTheOther()
    {
        var gate = new Gate();
        await using var service = new DefaultHookService(gate.Executor, options: new HookServiceOptions { QueueCapacity = 40 });
        await Send(service, "a", "a1");
        await gate.FirstStarted.WaitAsync(Ct);

        await Send(service, "a", "a2", "a3");
        await Send(service, "b", "b1");

        gate.Release();
        await service.WaitForQueuedHooksAsync(Ct);

        Assert.Equal(["a1", "a2", "b1", "a3"], gate.Ran);
    }

    [Fact]
    public async Task ADroppedHook_DoesNotThrowToTheRun_AndTheTenantShareFreesAsHooksRun()
    {
        var gate = new Gate();
        await using var service = new DefaultHookService(gate.Executor, options: new HookServiceOptions { QueueCapacity = 4 }); // share 1
        await Send(service, "t", "run");
        await gate.FirstStarted.WaitAsync(Ct);

        await Send(service, "t", "kept", "dropped"); // no exception

        gate.Release();
        await service.WaitForQueuedHooksAsync(Ct);
        Assert.Equal(["run", "kept"], gate.Ran);

        await Send(service, "t", "later");
        await service.WaitForQueuedHooksAsync(Ct);
        Assert.Equal("later", gate.Ran[^1]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void AShareBelowOne_IsRefused(int share)
        => Assert.Throws<ArgumentOutOfRangeException>(
            () => new DefaultHookService(new ScriptedExecutor(_ => Task.CompletedTask), options: new HookServiceOptions { QueueTenantShare = share }));
}
