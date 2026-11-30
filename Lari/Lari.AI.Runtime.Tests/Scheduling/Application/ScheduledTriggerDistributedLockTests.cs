using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Scheduling.Application;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Scheduling.Application;

public sealed class ScheduledTriggerDistributedLockTests
{
    [Fact]
    public async Task DispatchDueAsync_WhenTenantLockIsHeldElsewhere_SkipsTheTrigger()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var tenants = await CreateTenantsAsync("tenant-a");
        var enablement = await CreateEnablementAsync("tenant-a");
        var trigger = new RecordingTrigger("report-refresh", TimeSpan.FromMinutes(5));
        var locks = new FakeLockService(heldElsewhere: true);
        var service = new ScheduledTriggerDispatchService(
            [trigger],
            tenants,
            enablement,
            clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance,
            locks);

        clock.Advance(TimeSpan.FromMinutes(5));
        await service.DispatchDueAsync(cancellationToken);

        Assert.Empty(trigger.TenantIds);
        Assert.Equal(["scheduled-trigger:report-refresh:tenant-a"], locks.RequestedKeys);
    }

    [Fact]
    public async Task DispatchDueAsync_WhenLockIsAcquired_RunsTheTriggerAndReleasesTheLock()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var tenants = await CreateTenantsAsync("tenant-a");
        var enablement = await CreateEnablementAsync("tenant-a");
        var trigger = new RecordingTrigger("report-refresh", TimeSpan.FromMinutes(5));
        var locks = new FakeLockService(heldElsewhere: false);
        var service = new ScheduledTriggerDispatchService(
            [trigger],
            tenants,
            enablement,
            clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance,
            locks);

        clock.Advance(TimeSpan.FromMinutes(5));
        await service.DispatchDueAsync(cancellationToken);

        Assert.Equal(["tenant-a"], trigger.TenantIds);
        Assert.Equal(1, locks.ReleaseCount);
    }

    private static async Task<ITenantStore> CreateTenantsAsync(string tenantId)
    {
        var store = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        await store.CreateAsync(new Tenant(tenantId, tenantId, TenantStatus.Active, IsFirst: true, now, now));
        return store;
    }

    private static async Task<IModuleEnablementStore> CreateEnablementAsync(string tenantId)
    {
        var store = new InMemoryModuleEnablementStore();
        await store.UpsertAsync(
            new ModuleEnablementRecord(tenantId, "reporting", true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken);
        return store;
    }

    private sealed class RecordingTrigger(string triggerName, TimeSpan interval) : IScheduledTrigger
    {
        public string TriggerName { get; } = triggerName;
        public string ModuleName { get; } = "reporting";
        public TimeSpan Interval { get; } = interval;
        public List<string> TenantIds { get; } = [];

        public Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            TenantIds.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLockService(bool heldElsewhere) : IDistributedLockService
    {
        public List<string> RequestedKeys { get; } = [];

        public int ReleaseCount { get; private set; }

        public Task<IDistributedLockHandle?> AcquireLockAsync(
            string resourceKey,
            TimeSpan? expiry = null,
            CancellationToken cancellationToken = default)
        {
            RequestedKeys.Add(resourceKey);
            IDistributedLockHandle? handle = heldElsewhere ? null : new FakeHandle(this, resourceKey, expiry ?? TimeSpan.FromMinutes(5));
            return Task.FromResult(handle);
        }

        internal void RecordRelease() => ReleaseCount++;
    }

    private sealed class FakeHandle(FakeLockService owner, string resourceKey, TimeSpan expiry) : IDistributedLockHandle
    {
        public string ResourceKey { get; } = resourceKey;
        public string OwnerToken { get; } = Guid.NewGuid().ToString("N");
        public TimeSpan Expiry { get; } = expiry;

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
        {
            owner.RecordRelease();
            return Task.CompletedTask;
        }

        public void Dispose() => owner.RecordRelease();

        public ValueTask DisposeAsync()
        {
            owner.RecordRelease();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
