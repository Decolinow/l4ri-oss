using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Scheduling.Application;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Scheduling.Application;

public sealed class ScheduledTriggerDispatchServiceTests
{
    [Fact]
    public async Task DispatchDueAsync_RespectsIntervalAndModuleEnablement()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var tenants = await CreateTenantsAsync("enabled", "disabled", "other");
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            Enabled("enabled", "reporting"),
            TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            Enabled("other", "other-module"),
            TestContext.Current.CancellationToken);
        var trigger = new RecordingTrigger(
            "report-refresh",
            "reporting",
            TimeSpan.FromHours(1));
        var service = CreateService(trigger, tenants, enablement, clock);

        await service.DispatchDueAsync(TestContext.Current.CancellationToken);
        Assert.Empty(trigger.TenantIds);

        clock.Advance(TimeSpan.FromHours(1));
        await service.DispatchDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["enabled"], trigger.TenantIds);

        await service.DispatchDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["enabled"], trigger.TenantIds);

        clock.Advance(TimeSpan.FromHours(1));
        await service.DispatchDueAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["enabled", "enabled"], trigger.TenantIds);
    }

    [Fact]
    public async Task DispatchDueAsync_IsolatesFailuresPerTenantAndTrigger()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var tenants = await CreateTenantsAsync("failing", "healthy");
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            Enabled("failing", "reporting"),
            TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(
            Enabled("healthy", "reporting"),
            TestContext.Current.CancellationToken);
        var throwing = new RecordingTrigger(
            "throwing-trigger",
            "reporting",
            TimeSpan.FromMinutes(5),
            tenantId => tenantId == "failing");
        var healthy = new RecordingTrigger(
            "healthy-trigger",
            "reporting",
            TimeSpan.FromMinutes(5));
        var service = CreateService(throwing, healthy, tenants, enablement, clock);

        clock.Advance(TimeSpan.FromMinutes(5));
        await service.DispatchDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["failing", "healthy"], throwing.TenantIds.OrderBy(id => id));
        Assert.Equal(["failing", "healthy"], healthy.TenantIds.OrderBy(id => id));
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Deleted)]
    public async Task DispatchDueAsync_DoesNotRunAnInactiveTenant_AndResumesWhenItIsActiveAgain(TenantStatus status)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var tenants = await CreateTenantsAsync("first", "stopped");
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(Enabled("first", "reporting"), ct);
        await enablement.UpsertAsync(Enabled("stopped", "reporting"), ct);
        var stopped = (await tenants.GetAsync("stopped", ct))!;
        await tenants.UpdateAsync(stopped with { Status = status }, ct);
        var trigger = new RecordingTrigger("publish", "reporting", TimeSpan.FromHours(1));
        var service = CreateService(trigger, tenants, enablement, clock);

        clock.Advance(TimeSpan.FromHours(1));
        await service.DispatchDueAsync(ct);
        Assert.Equal(["first"], trigger.TenantIds);

        if (status == TenantStatus.Suspended)
        {
            await tenants.UpdateAsync(stopped with { Status = TenantStatus.Active }, ct);
            clock.Advance(TimeSpan.FromHours(1));
            await service.DispatchDueAsync(ct);
            Assert.Equal(["first", "first", "stopped"], trigger.TenantIds.OrderBy(id => id));
        }
    }

    [Fact]
    public void Constructor_RejectsInvalidTriggerInterval()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var tenants = new InMemoryTenantStore();
        var enablement = new InMemoryModuleEnablementStore();

        Assert.Throws<ArgumentOutOfRangeException>(() => CreateService(
            new RecordingTrigger("invalid", "reporting", TimeSpan.Zero),
            tenants,
            enablement,
            clock));
    }

    private static ScheduledTriggerDispatchService CreateService(
        RecordingTrigger trigger,
        ITenantStore tenants,
        IModuleEnablementStore enablement,
        TimeProvider clock)
        => CreateService([trigger], tenants, enablement, clock);

    private static ScheduledTriggerDispatchService CreateService(
        RecordingTrigger first,
        RecordingTrigger second,
        ITenantStore tenants,
        IModuleEnablementStore enablement,
        TimeProvider clock)
        => CreateService([first, second], tenants, enablement, clock);

    private static ScheduledTriggerDispatchService CreateService(
        IEnumerable<IScheduledTrigger> triggers,
        ITenantStore tenants,
        IModuleEnablementStore enablement,
        TimeProvider clock)
        => new(
            triggers,
            tenants,
            enablement,
            clock,
            NullLogger<ScheduledTriggerDispatchService>.Instance);

    private static ModuleEnablementRecord Enabled(string tenantId, string moduleName)
        => new(tenantId, moduleName, true, DateTimeOffset.UtcNow, "test");

    private static async Task<ITenantStore> CreateTenantsAsync(params string[] tenantIds)
    {
        var store = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < tenantIds.Length; index++)
        {
            await store.CreateAsync(new Tenant(
                tenantIds[index],
                tenantIds[index],
                TenantStatus.Active,
                IsFirst: index == 0,
                now,
                now));
        }

        return store;
    }

    private sealed class RecordingTrigger(
        string triggerName,
        string moduleName,
        TimeSpan interval,
        Func<string, bool>? shouldThrow = null) : IScheduledTrigger
    {
        public string TriggerName { get; } = triggerName;
        public string ModuleName { get; } = moduleName;
        public TimeSpan Interval { get; } = interval;
        public List<string> TenantIds { get; } = [];

        public Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TenantIds.Add(tenantId);
            if (shouldThrow?.Invoke(tenantId) == true)
            {
                throw new InvalidOperationException("expected trigger failure");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
