using Lari.AI.Core.Identity.Configuration;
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

public sealed class ScheduledTriggerDailyTests
{
    private readonly InMemoryTenantStore _tenants = new();
    private readonly InMemoryModuleEnablementStore _enablement = new();
    private readonly InMemorySystemSettingsStore _settings = new();
    private readonly ManualClock _clock = new(DateTimeOffset.Parse("2026-12-21T00:00:00Z"));

    [Fact]
    public async Task RunsOnceAtTheLocalTime_WhicheverReplicaPasses()
    {
        await AddTenantAsync("a", "America/Sao_Paulo");
        var store = new InMemoryScheduledTriggerRunStore();
        var trigger = new Daily(new TimeOnly(9, 0));
        var one = Create(trigger, store);
        var two = Create(trigger, store);

        await PassAsync("2026-12-21T11:59:00Z", one, two);
        Assert.Empty(trigger.Runs);

        await PassAsync("2026-12-21T12:00:00Z", one, two);
        await PassAsync("2026-12-21T18:00:00Z", two, one);
        Assert.Single(trigger.Runs);

        await PassAsync("2026-12-22T12:00:00Z", one, two);
        Assert.Equal(2, trigger.Runs.Count);
    }

    [Fact]
    public async Task EachTenantFollowsItsOwnZone_AndAnUnknownZoneMeansUtc()
    {
        await AddTenantAsync("lisbon", "Europe/Lisbon");
        await AddTenantAsync("tokyo", "Asia/Tokyo");
        await AddTenantAsync("broken", "Nowhere/Nothing");
        var trigger = new Daily(new TimeOnly(9, 0));
        var service = Create(trigger, new InMemoryScheduledTriggerRunStore());

        await PassAsync("2026-12-21T00:00:00Z", service);
        Assert.Equal(["tokyo"], trigger.Runs);

        await PassAsync("2026-12-21T09:00:00Z", service);
        Assert.Equal(["broken", "lisbon", "tokyo"], trigger.Runs.Order());
    }

    [Theory]
    // Lisbon skips 01:00-02:00 on 2027-03-28: the run happens at the first instant after the gap.
    [InlineData("2027-03-28T00:59:00Z", "2027-03-28T01:00:00Z")]
    // Lisbon repeats 01:00-02:00 on 2027-10-31: the run happens at the first of the two.
    [InlineData("2027-10-31T00:29:00Z", "2027-10-31T00:30:00Z")]
    public async Task DaylightSaving(string before, string due)
    {
        _clock.Set(DateTimeOffset.Parse(before).AddHours(-12));
        await AddTenantAsync("a", "Europe/Lisbon");
        var trigger = new Daily(new TimeOnly(1, 30));
        var service = Create(trigger, new InMemoryScheduledTriggerRunStore());

        await PassAsync(before, service);
        Assert.Empty(trigger.Runs);
        await PassAsync(due, service);
        Assert.Single(trigger.Runs);
        await PassAsync(DateTimeOffset.Parse(due).AddHours(1).ToString("O"), service);
        Assert.Single(trigger.Runs);
    }

    [Fact]
    public async Task ADurableStoreRunsAMissedTimeOnceOnTheSameDay_AndNotAgainAfterARestart()
    {
        await AddTenantAsync("a", "UTC");
        var store = new DurableStore();
        var trigger = new Daily(new TimeOnly(9, 0));
        _clock.Set(DateTimeOffset.Parse("2026-12-23T15:00:00Z"));

        await Create(trigger, store).DispatchDueAsync(TestContext.Current.CancellationToken);
        await Create(trigger, store).DispatchDueAsync(TestContext.Current.CancellationToken);

        Assert.Single(trigger.Runs);
    }

    [Fact]
    public async Task WithoutADurableStore_ATimeAlreadyPassedAtStartupWaitsForTheNextDay()
    {
        await AddTenantAsync("a", "UTC");
        var trigger = new Daily(new TimeOnly(9, 0));
        _clock.Set(DateTimeOffset.Parse("2026-12-21T15:00:00Z"));
        var service = Create(trigger, new InMemoryScheduledTriggerRunStore());

        await PassAsync("2026-12-21T15:01:00Z", service);
        Assert.Empty(trigger.Runs);
        await PassAsync("2026-12-22T09:00:00Z", service);
        Assert.Single(trigger.Runs);
    }

    [Fact]
    public async Task RunsOnlyOnItsDays_AndOnlyWhileTheModuleIsEnabled()
    {
        await AddTenantAsync("a", "UTC");
        var trigger = new Daily(new TimeOnly(9, 0)) { Days = [DayOfWeek.Tuesday] };
        var service = Create(trigger, new InMemoryScheduledTriggerRunStore());

        await PassAsync("2026-12-21T10:00:00Z", service); // Monday
        Assert.Empty(trigger.Runs);
        await PassAsync("2026-12-22T10:00:00Z", service);
        Assert.Single(trigger.Runs);

        await _enablement.UpsertAsync(new ModuleEnablementRecord("a", "reporting", false, _clock.GetUtcNow(), "test"), TestContext.Current.CancellationToken);
        await PassAsync("2026-12-29T10:00:00Z", service);
        Assert.Single(trigger.Runs);
    }

    [Fact]
    public async Task AZoneChangeDoesNotRunTwiceOnOneLocalDate()
    {
        await AddTenantAsync("a", "Asia/Tokyo");
        var trigger = new Daily(new TimeOnly(9, 0));
        var service = Create(trigger, new InMemoryScheduledTriggerRunStore());

        await PassAsync("2026-12-21T00:00:00Z", service);
        await SetZoneAsync("a", "America/Sao_Paulo");
        await PassAsync("2026-12-21T12:00:00Z", service);
        Assert.Equal(2, trigger.Runs.Count); // the 21st in Tokyo began on the 20th in Sao Paulo

        await SetZoneAsync("a", "UTC");
        await PassAsync("2026-12-21T13:00:00Z", service);
        Assert.Equal(2, trigger.Runs.Count);
    }

    [Fact]
    public void ANameUsedByBothKindsIsRefused()
        => Assert.Throws<ArgumentException>(() => new ScheduledTriggerDispatchService(
            [new Fixed()], _tenants, _enablement, _clock, NullLogger<ScheduledTriggerDispatchService>.Instance,
            dailyTriggers: [new Daily(new TimeOnly(9, 0))]));

    [Fact]
    public async Task TheDefaultStoreClaimsOnlyWhenTheLastStartIsOlderThanTheBoundary()
    {
        var ct = TestContext.Current.CancellationToken;
        IScheduledTriggerRunStore store = new InMemoryScheduledTriggerRunStore();
        var midnight = DateTimeOffset.Parse("2026-12-21T00:00:00Z");

        Assert.True(await store.TryClaimSinceAsync("t", "a", midnight, midnight, ct));
        Assert.False(await store.TryClaimSinceAsync("t", "a", midnight.AddHours(1), midnight, ct));
        Assert.True(await store.TryClaimSinceAsync("t", "a", midnight.AddDays(1), midnight.AddDays(1), ct));
    }

    private ScheduledTriggerDispatchService Create(IDailyScheduledTrigger trigger, IScheduledTriggerRunStore store)
        => new(
            [], _tenants, _enablement, _clock, NullLogger<ScheduledTriggerDispatchService>.Instance,
            null, store, null, [trigger], _settings);

    private async Task PassAsync(string instant, params ScheduledTriggerDispatchService[] services)
    {
        _clock.Set(DateTimeOffset.Parse(instant));
        foreach (var service in services) await service.DispatchDueAsync(TestContext.Current.CancellationToken);
    }

    private async Task AddTenantAsync(string id, string zone)
    {
        var now = _clock.GetUtcNow();
        await _tenants.CreateAsync(new Tenant(id, id, TenantStatus.Active, IsFirst: false, now, now));
        await _enablement.UpsertAsync(new ModuleEnablementRecord(id, "reporting", true, now, "test"), TestContext.Current.CancellationToken);
        await SetZoneAsync(id, zone);
    }

    private async Task SetZoneAsync(string id, string zone)
        => await _settings.UpsertAsync(
            LariSystemSettings.CreateDefault(id) with { Presentation = new TenantPresentationSettings { TimeZone = zone } },
            TestContext.Current.CancellationToken);

    private sealed class Daily(TimeOnly time) : IDailyScheduledTrigger
    {
        public List<string> Runs { get; } = [];
        public string TriggerName => "daily";
        public string ModuleName => "reporting";
        public TimeOnly LocalTime => time;
        public IReadOnlyCollection<DayOfWeek> Days { get; init; } = Enum.GetValues<DayOfWeek>();

        public Task RunAsync(string tenantId, CancellationToken cancellationToken)
        {
            lock (Runs) Runs.Add(tenantId);
            return Task.CompletedTask;
        }
    }

    private sealed class Fixed : IScheduledTrigger
    {
        public string TriggerName => "daily";
        public string ModuleName => "reporting";
        public TimeSpan Interval => TimeSpan.FromMinutes(1);
        public Task RunAsync(string tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class DurableStore : IScheduledTriggerRunStore
    {
        private readonly InMemoryScheduledTriggerRunStore _inner = new();
        public bool IsDurable => true;
        public Task<ScheduledTriggerRunRecord?> GetAsync(string t, string tenant, CancellationToken ct) => _inner.GetAsync(t, tenant, ct);
        public Task SaveAsync(ScheduledTriggerRunRecord record, CancellationToken ct) => _inner.SaveAsync(record, ct);
        public Task<IReadOnlyList<ScheduledTriggerRunRecord>> ListAsync(CancellationToken ct) => _inner.ListAsync(ct);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Set(DateTimeOffset instant) => _now = instant.ToUniversalTime();
    }
}
