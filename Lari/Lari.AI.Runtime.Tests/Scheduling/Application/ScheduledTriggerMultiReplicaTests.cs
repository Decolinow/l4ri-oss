using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Scheduling.Application;
using Lari.AI.Runtime.Scheduling.Infrastructure;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Scheduling.Application;

public sealed class ScheduledTriggerMultiReplicaTests
{
    [Fact]
    public async Task TwoDispatchersSharingLockStoreAndClock_RunTheTriggerOncePerInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var locks = new SharedLockService();
        var store = new InMemoryScheduledTriggerRunStore();
        var triggerA = new CountingTrigger(TimeSpan.FromMinutes(10));
        var triggerB = new CountingTrigger(TimeSpan.FromMinutes(10));
        var replicaA = CreateService(triggerA, tenants, enablement, clock, locks, store);
        var replicaB = CreateService(triggerB, tenants, enablement, clock, locks, store);

        clock.Advance(TimeSpan.FromMinutes(10));
        await replicaA.DispatchDueAsync(ct);
        await replicaB.DispatchDueAsync(ct);

        Assert.Equal(1, triggerA.Runs + triggerB.Runs);

        clock.Advance(TimeSpan.FromMinutes(10));
        await replicaB.DispatchDueAsync(ct);
        await replicaA.DispatchDueAsync(ct);

        Assert.Equal(2, triggerA.Runs + triggerB.Runs);
    }

    [Fact]
    public async Task WithDurableStore_ARestartDoesNotResetTheClock()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var store = new DurableStore();
        await store.SaveAsync(
            new ScheduledTriggerRunRecord(
                "counting", "tenant-a", clock.GetUtcNow().AddHours(-23), clock.GetUtcNow().AddHours(-23), ScheduledTriggerOutcome.Succeeded),
            ct);

        // The process restarts one hour before the daily trigger is due: it must not wait a whole new day.
        var trigger = new CountingTrigger(TimeSpan.FromHours(24));
        var restarted = CreateService(trigger, tenants, enablement, clock, null, store);
        await restarted.DispatchDueAsync(ct);
        Assert.Equal(0, trigger.Runs);

        clock.Advance(TimeSpan.FromHours(1));
        var restartedAgain = CreateService(trigger, tenants, enablement, clock, null, store);
        await restartedAgain.DispatchDueAsync(ct);
        Assert.Equal(1, trigger.Runs);

        var record = await store.GetAsync("counting", "tenant-a", ct);
        Assert.Equal(ScheduledTriggerOutcome.Succeeded, record!.LastOutcome);
        Assert.Equal(clock.GetUtcNow(), record.LastStartedAt);
    }

    [Fact]
    public async Task ASlowTriggerDoesNotDelayTheOthers()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var slow = new BlockingTrigger("slow");
        var fast = new CountingTrigger(TimeSpan.FromMinutes(1), "fast");
        var service = new ScheduledTriggerDispatchService(
            [slow, fast], tenants, enablement, clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance,
            null, new InMemoryScheduledTriggerRunStore(),
            new ScheduledTriggerDispatchOptions { MaxParallelism = 2 });

        clock.Advance(TimeSpan.FromMinutes(1));
        var pass = service.DispatchDueAsync(ct);
        await fast.Ran.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.False(pass.IsCompleted);
        slow.Release.SetResult();
        await pass;
    }

    [Fact]
    public async Task APassThatArrivesAfterALateOneStillRunsTheTrigger()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var trigger = new CountingTrigger(TimeSpan.FromMinutes(1), "steady");
        var service = CreateService(trigger, tenants, enablement, clock, null, new InMemoryScheduledTriggerRunStore());

        // The timer ticks on a fixed grid; the first tick is handled 20 ms late, the second on time.
        clock.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromMilliseconds(20));
        await service.DispatchDueAsync(ct);
        clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromMilliseconds(20));
        await service.DispatchDueAsync(ct);

        Assert.Equal(2, trigger.Runs);
    }

    [Fact]
    public async Task ATriggerDoesNotRunWellBeforeItsInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var trigger = new CountingTrigger(TimeSpan.FromMinutes(1), "steady");
        var service = CreateService(trigger, tenants, enablement, clock, null, new InMemoryScheduledTriggerRunStore());

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.DispatchDueAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(58));
        await service.DispatchDueAsync(ct);

        Assert.Equal(1, trigger.Runs);
    }

    [Fact]
    public async Task ATriggerThatExceedsItsTimeLimitIsCancelledAndRecorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var store = new InMemoryScheduledTriggerRunStore();
        var trigger = new BlockingTrigger("hangs");
        var service = new ScheduledTriggerDispatchService(
            [trigger], tenants, enablement, clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance,
            null, store,
            new ScheduledTriggerDispatchOptions { ExecutionTimeout = TimeSpan.FromMilliseconds(50) });

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.DispatchDueAsync(ct);

        var record = await store.GetAsync("hangs", "tenant-a", ct);
        Assert.Equal(ScheduledTriggerOutcome.TimedOut, record!.LastOutcome);
        Assert.True(trigger.Cancelled);
    }

    [Fact]
    public async Task AFailingTriggerIsRecordedWithItsError()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var (tenants, enablement) = await CreateWorldAsync("tenant-a");
        var store = new InMemoryScheduledTriggerRunStore();
        var trigger = new CountingTrigger(TimeSpan.FromMinutes(1), "boom") { Fail = true };
        var service = CreateService(trigger, tenants, enablement, clock, null, store);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.DispatchDueAsync(ct);

        var record = await store.GetAsync("boom", "tenant-a", ct);
        Assert.Equal(ScheduledTriggerOutcome.Failed, record!.LastOutcome);
        Assert.Equal("boom", record.LastError);
        Assert.NotNull(record.LastFinishedAt);
    }

    [Fact]
    public async Task LockRenewal_KeepsTheLockWhileWorkRunsAndCancelsWorkWhenTheLockIsLost()
    {
        var ct = TestContext.Current.CancellationToken;
        var handle = new RenewableHandle(TimeSpan.FromMilliseconds(30), loseAfterRenewals: 2);
        var cancelled = false;

        var stillHeld = await DistributedLockRenewal.RunWithRenewalAsync(
            handle,
            TimeProvider.System,
            async token =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    throw;
                }
            },
            ct);

        Assert.False(stillHeld);
        Assert.True(cancelled);
        Assert.True(handle.Renewals >= 2);
    }

    [Fact]
    public async Task LockRenewal_ReportsHeldWhenTheWorkEndsFirst()
    {
        var handle = new RenewableHandle(TimeSpan.FromSeconds(30), loseAfterRenewals: int.MaxValue);
        var ran = false;

        var stillHeld = await DistributedLockRenewal.RunWithRenewalAsync(
            handle, TimeProvider.System, _ => { ran = true; return Task.CompletedTask; },
            TestContext.Current.CancellationToken);

        Assert.True(stillHeld);
        Assert.True(ran);
    }

    private static ScheduledTriggerDispatchService CreateService(
        IScheduledTrigger trigger,
        ITenantStore tenants,
        IModuleEnablementStore enablement,
        TimeProvider clock,
        IDistributedLockService? locks,
        IScheduledTriggerRunStore store)
        => new(
            [trigger], tenants, enablement, clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance,
            locks, store);

    private static async Task<(ITenantStore, IModuleEnablementStore)> CreateWorldAsync(string tenantId)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        await tenants.CreateAsync(new Tenant(tenantId, tenantId, TenantStatus.Active, IsFirst: true, now, now));
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(tenantId, "reporting", true, now, "test"), ct);
        return (tenants, enablement);
    }

    private sealed class CountingTrigger(TimeSpan interval, string name = "counting") : IScheduledTrigger
    {
        public string TriggerName { get; } = name;
        public string ModuleName => "reporting";
        public TimeSpan Interval { get; } = interval;
        public int Runs;
        public bool Fail { get; init; }
        public TaskCompletionSource Ran { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Runs);
            Ran.TrySetResult();
            return Fail ? Task.FromException(new InvalidOperationException("boom")) : Task.CompletedTask;
        }
    }

    private sealed class BlockingTrigger(string name) : IScheduledTrigger
    {
        public string TriggerName { get; } = name;
        public string ModuleName => "reporting";
        public TimeSpan Interval => TimeSpan.FromMinutes(1);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }

        public async Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }
    }

    private sealed class DurableStore : IScheduledTriggerRunStore
    {
        private readonly InMemoryScheduledTriggerRunStore _inner = new();
        public bool IsDurable => true;
        public Task<ScheduledTriggerRunRecord?> GetAsync(string t, string tenant, CancellationToken ct) => _inner.GetAsync(t, tenant, ct);
        public Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken ct) => _inner.SaveAsync(record, ct);
        public Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken ct) => _inner.ListAsync(ct);
    }

    private sealed class SharedLockService : IDistributedLockService
    {
        private readonly HashSet<string> _held = [];

        public Task<IDistributedLockHandle?> AcquireLockAsync(
            string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            lock (_held)
            {
                if (!_held.Add(resourceKey))
                {
                    return Task.FromResult<IDistributedLockHandle?>(null);
                }
            }

            return Task.FromResult<IDistributedLockHandle?>(new Handle(this, resourceKey, expiry ?? TimeSpan.FromMinutes(5)));
        }

        private void Free(string key)
        {
            lock (_held)
            {
                _held.Remove(key);
            }
        }

        private sealed class Handle(SharedLockService owner, string key, TimeSpan expiry) : IDistributedLockHandle
        {
            public string ResourceKey => key;
            public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
            public TimeSpan Expiry => expiry;
            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
            public Task ReleaseAsync(CancellationToken cancellationToken = default) { owner.Free(key); return Task.CompletedTask; }
            public void Dispose() => owner.Free(key);
            public ValueTask DisposeAsync() { owner.Free(key); return ValueTask.CompletedTask; }
        }
    }

    private sealed class RenewableHandle(TimeSpan expiry, int loseAfterRenewals) : IDistributedLockHandle
    {
        private int _renewals;
        public int Renewals => Volatile.Read(ref _renewals);
        public string ResourceKey => "k";
        public string OwnerToken => "o";
        public TimeSpan Expiry => expiry;
        public Task<bool> RenewAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Interlocked.Increment(ref _renewals) <= loseAfterRenewals);
        public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
