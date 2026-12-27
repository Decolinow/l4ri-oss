using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Scheduling.Application;
using Lari.AI.Runtime.Scheduling.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Scheduling.Application;

/// <summary>One tenant's hanging or noisy trigger run does not reach the other tenants, and what a run says when it fails is kept short.</summary>
public sealed class ScheduledTriggerIsolationTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task ATenantWhoseRunHangsDoesNotHoldTheOtherTenantsOfTheSameTrigger()
    {
        var ct = TestContext.Current.CancellationToken;
        var trigger = new TenantTrigger("tenant-a");
        var (service, clock, _) = await CreateAsync(trigger, "tenant-a", "tenant-b", "tenant-c");

        clock.Advance(Interval);
        var pass = service.DispatchDueAsync(ct);

        await trigger.RanFor("tenant-b").WaitAsync(Wait, ct);
        await trigger.RanFor("tenant-c").WaitAsync(Wait, ct);
        Assert.False(pass.IsCompleted);
        trigger.Release.SetResult();
        await pass;
    }

    [Fact]
    public async Task WhileATenantRunIsStillGoingTheNextPassRunsTheOtherTenantsAndDoesNotStartItAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        var trigger = new TenantTrigger("tenant-a");
        var (service, clock, _) = await CreateAsync(trigger, "tenant-a", "tenant-b");

        clock.Advance(Interval);
        var first = service.DispatchDueAsync(ct);
        await trigger.RanFor("tenant-b").WaitAsync(Wait, ct);

        clock.Advance(Interval);
        await service.DispatchDueAsync(ct).WaitAsync(Wait, ct);

        Assert.Equal(1, trigger.RunsFor("tenant-a"));
        Assert.Equal(2, trigger.RunsFor("tenant-b"));
        trigger.Release.SetResult();
        await first;
    }

    [Fact]
    public async Task TheTimerKeepsFiringWhileARunHangs()
    {
        var ct = TestContext.Current.CancellationToken;
        var trigger = new TenantTrigger("tenant-a") { Period = TimeSpan.FromMilliseconds(20) };
        var (service, _, _) = await CreateAsync(trigger, TimeProvider.System, "tenant-a", "tenant-b");

        await service.StartAsync(ct);
        try
        {
            await trigger.RanTimes("tenant-b", 3).WaitAsync(Wait, ct);
            Assert.Equal(1, trigger.RunsFor("tenant-a"));
        }
        finally
        {
            trigger.Release.TrySetResult();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TheStoredErrorOfAFailedRunIsRedactedAndCut()
    {
        var ct = TestContext.Current.CancellationToken;
        var trigger = new TenantTrigger(null)
        {
            Failure = "call failed: Authorization: Bearer abcdefghijklmnop0123 password=hunter2 " + new string('x', 100_000)
        };
        var (service, clock, store) = await CreateAsync(trigger, "tenant-a");

        clock.Advance(Interval);
        await service.DispatchDueAsync(ct);

        var record = await store.GetAsync(trigger.TriggerName, "tenant-a", ct);
        Assert.Equal(ScheduledTriggerOutcome.Failed, record!.LastOutcome);
        Assert.StartsWith("call failed:", record.LastError);
        Assert.DoesNotContain("abcdefghijklmnop0123", record.LastError);
        Assert.DoesNotContain("hunter2", record.LastError);
        Assert.InRange(record.LastError!.Length, 1, 1_000);
    }

    private static Task<(ScheduledTriggerDispatchService, StepClock, IScheduledTriggerRunStore)> CreateAsync(
        TenantTrigger trigger, params string[] tenantIds)
        => CreateAsync(trigger, null, tenantIds);

    private static async Task<(ScheduledTriggerDispatchService, StepClock, IScheduledTriggerRunStore)> CreateAsync(
        TenantTrigger trigger, TimeProvider? time, params string[] tenantIds)
    {
        var tenants = new InMemoryTenantStore();
        var enablement = new InMemoryModuleEnablementStore();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < tenantIds.Length; index++)
        {
            await tenants.CreateAsync(new Tenant(tenantIds[index], tenantIds[index], TenantStatus.Active, IsFirst: index == 0, now, now));
            await enablement.UpsertAsync(new ModuleEnablementRecord(tenantIds[index], "reporting", true, now, "test"), TestContext.Current.CancellationToken);
        }

        var clock = new StepClock(now);
        var store = new InMemoryScheduledTriggerRunStore();
        var service = new ScheduledTriggerDispatchService(
            [trigger], tenants, enablement, time ?? clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance, null, store);
        return (service, clock, store);
    }

    private sealed class StepClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }

    /// <summary>Hangs until released for one tenant, and counts the runs of every tenant.</summary>
    private sealed class TenantTrigger(string? hangingTenant) : IScheduledTrigger
    {
        private readonly Dictionary<string, int> _runs = [];
        private readonly List<(string Tenant, int Count, TaskCompletionSource Reached)> _waiters = [];

        public string TriggerName => "isolation";
        public string ModuleName => "reporting";
        public TimeSpan Period { get; init; } = TimeSpan.FromMinutes(1);
        public TimeSpan Interval => Period;
        public string? Failure { get; init; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int RunsFor(string tenantId)
        {
            lock (_runs) return _runs.GetValueOrDefault(tenantId);
        }

        public Task RanFor(string tenantId) => RanTimes(tenantId, 1);

        public Task RanTimes(string tenantId, int count)
        {
            lock (_runs)
            {
                if (_runs.GetValueOrDefault(tenantId) >= count) return Task.CompletedTask;
                var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((tenantId, count, reached));
                return reached.Task;
            }
        }

        public Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            lock (_runs)
            {
                var runs = _runs[tenantId] = _runs.GetValueOrDefault(tenantId) + 1;
                foreach (var waiter in _waiters.Where(w => w.Tenant == tenantId && runs >= w.Count)) waiter.Reached.TrySetResult();
            }

            if (Failure is not null) return Task.FromException(new InvalidOperationException(Failure));
            return tenantId == hangingTenant ? Release.Task.WaitAsync(cancellationToken) : Task.CompletedTask;
        }
    }
}
