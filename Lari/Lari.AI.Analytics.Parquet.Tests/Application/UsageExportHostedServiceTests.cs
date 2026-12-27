using Lari.AI.Analytics.Parquet.Application;
using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Storage.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Analytics.Parquet.Tests.Application;

public sealed class UsageExportHostedServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ExportWorld World, InMemoryTenantStore Tenants, UsageExportHostedService Hosted, UsageExportService Service)> BuildAsync(Action<Lari.AI.Analytics.Parquet.Configuration.UsageExportOptions>? configure = null)
    {
        var world = new ExportWorld(configure);
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant("t1", "One", TenantStatus.Active, true, world.Clock.Now, world.Clock.Now), Ct);
        await tenants.CreateAsync(new Tenant("gone", "Gone", TenantStatus.Deleted, false, world.Clock.Now, world.Clock.Now), Ct);
        await world.AddLedgerAsync(ExportWorld.Day, 1);
        var service = world.Service();
        return (world, tenants, new UsageExportHostedService(tenants, service, world.State, world.Options, world.Clock), service);
    }

    [Fact]
    public async Task ATenantIsExportedOnceTheScheduleHasPassed_AndNotAgainTheSameDay()
    {
        var (world, _, hosted, _) = await BuildAsync(); // 10:00 UTC, schedule 02:30
        using var _w = world;

        var first = await hosted.RunPassAsync(Ct);
        var second = await hosted.RunPassAsync(Ct);

        Assert.Equal((1, 0), (first, second));
        Assert.Contains(await world.KeysAsync(), key => key.EndsWith("part-v1-000001.parquet", StringComparison.Ordinal));
        world.Clock.Now = world.Clock.Now.AddDays(1);
        await world.AddLedgerAsync(new DateOnly(2026, 11, 26), 2);
        Assert.Equal(1, await hosted.RunPassAsync(Ct)); // the next day's schedule
    }

    [Fact]
    public async Task NothingRunsBeforeTheSchedule_OrWhileTheHostSwitchIsOff()
    {
        var (world, _, hosted, _) = await BuildAsync(options => options.Schedule = new TimeOnly(23, 0));
        using var _w = world;
        Assert.Equal(0, await hosted.RunPassAsync(Ct));
        Assert.Empty(await world.KeysAsync());

        var (off, _, offHosted, _) = await BuildAsync(options => options.Enabled = false);
        using var _o = off;
        Assert.Equal(0, await offHosted.RunPassAsync(Ct));
    }

    [Fact]
    public async Task AFailedTenantIsTriedAgainOnlyAfterTheRetryWait()
    {
        var (world, _, hosted, _) = await BuildAsync();
        using var _w = world;
        world.Storage.FailOnPut = 1;

        Assert.Equal(0, await hosted.RunPassAsync(Ct)); // failed: no day exported
        Assert.NotNull((await world.State.GetStatusAsync("t1", Ct)).LastError);
        world.Storage.FailOnPut = 0;
        var putsAfterFailure = world.Storage.Puts;

        world.Clock.Now = world.Clock.Now.AddMinutes(10);
        Assert.Equal(0, await hosted.RunPassAsync(Ct));
        Assert.Equal(putsAfterFailure, world.Storage.Puts); // still waiting

        world.Clock.Now = world.Clock.Now.AddMinutes(25);
        Assert.Equal(1, await hosted.RunPassAsync(Ct));
        Assert.Null((await world.State.GetStatusAsync("t1", Ct)).LastError);
    }

    [Fact]
    public async Task ATenantThatAnotherReplicaHolds_IsSkippedWithoutAnError()
    {
        var (world, _, hosted, _) = await BuildAsync();
        using var _w = world;
        world.Locks = new FakeLocks { Busy = true };
        var busy = new UsageExportHostedService(
            (await BuildTenantsAsync(world)), world.Service(), world.State, world.Options, world.Clock);

        Assert.Equal(0, await busy.RunPassAsync(Ct));
        Assert.Empty(await world.KeysAsync());
    }

    private static async Task<InMemoryTenantStore> BuildTenantsAsync(ExportWorld world)
    {
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant("t1", "One", TenantStatus.Active, true, world.Clock.Now, world.Clock.Now), CancellationToken.None);
        return tenants;
    }

    [Fact]
    public void TheKeysAreTheDocumentedLayout()
    {
        var day = new DateOnly(2026, 11, 25);

        Assert.Equal("usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet", UsageExportKeys.Part("usage", UsageExportDataset.Ledger, day, 1, 1));
        Assert.Equal("analytics/exports/v1/dataset=rollup/date=2026-11-25/part-v3-000012.parquet", UsageExportKeys.Part("analytics/exports/", UsageExportDataset.Rollup, day, 3, 12));
        Assert.Equal("usage/v1/dataset=generation/date=2026-11-25/", UsageExportKeys.DayFolder("usage", UsageExportDataset.Generation, day));
        Assert.Equal("usage/v1/_manifest/date=2026-11-25.json", UsageExportKeys.Manifest("usage", day));
        Assert.True(UsageExportKeys.IsPartKey("usage/v1/dataset=ledger/date=2026-11-25/part-v2-000009.parquet"));
        Assert.False(UsageExportKeys.IsPartKey("usage/v1/_manifest/date=2026-11-25.json"));
    }

    [Fact]
    public void TheServiceAndTheTriggerAreRegistered_OnlyWhenAStateStoreIsRegistered()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new KeyValuePair<string, string?>("Billing:Export:Enabled", "false")]).Build();

        var without = new ServiceCollection().AddLariUsageExport(configuration);
        Assert.DoesNotContain(without, d => d.ServiceType == typeof(IUsageExportService));

        var with = new ServiceCollection()
            .AddSingleton<IUsageExportStateStore, InMemoryUsageExportStateStore>()
            .AddSingleton<IStorageUsageResolver>(new FakeResolver(_ => null!))
            .AddLariUsageExport(configuration);
        using var provider = with.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<IUsageExportService>());
        Assert.Contains(with, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService));
    }
}
