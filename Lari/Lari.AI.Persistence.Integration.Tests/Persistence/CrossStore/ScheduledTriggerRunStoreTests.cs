using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Persistence.MongoDB.Scheduling;
using Lari.AI.Persistence.PostgreSql.Scheduling;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The scheduled trigger run store against a real database: of several replicas claiming the same interval exactly one wins, a claim
/// after the interval wins again, and the saved result of a run is read back.
/// </summary>
public abstract class ScheduledTriggerRunStoreTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    protected abstract Task<IScheduledTriggerRunStore?> CreateStoreAsync();

    protected abstract ValueTask DisposeStoreAsync();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    private async Task<IScheduledTriggerRunStore> StartAsync()
    {
        var store = await CreateStoreAsync();
        if (store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return store;
    }

    [Fact]
    public async Task Claim_ByManyReplicasAtOnce_HasExactlyOneWinner()
    {
        var store = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";

        for (var round = 0; round < 5; round++)
        {
            var at = Start.AddMinutes(round * 11);
            var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
                Task.Run(() => store.TryClaimAsync("digest", tenant, at, Interval, ct), ct)));
            Assert.Equal(1, results.Count(claimed => claimed));
        }
    }

    [Fact]
    public async Task Claim_InsideTheIntervalIsRefusedAndAtItsEdgeIsGranted()
    {
        var store = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";

        Assert.True(await store.TryClaimAsync("digest", tenant, Start, Interval, ct));
        Assert.False(await store.TryClaimAsync("digest", tenant, Start.AddMinutes(9), Interval, ct));
        Assert.True(await store.TryClaimAsync("digest", tenant, Start.AddMinutes(10), Interval, ct));
        Assert.True(await store.TryClaimAsync("digest", $"{tenant}-b", Start.AddMinutes(10), Interval, ct));
        Assert.True(await store.TryClaimAsync("other-trigger", tenant, Start.AddMinutes(10), Interval, ct));
    }

    [Fact]
    public async Task ClaimSince_IsGrantedOncePerDueInstant_AndByExactlyOneReplica()
    {
        var store = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";

        var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ =>
            Task.Run(() => store.TryClaimSinceAsync("digest", tenant, Start, Start, ct), ct)));
        Assert.Equal(1, results.Count(claimed => claimed));

        // A run that started exactly at the due instant already served it.
        Assert.False(await store.TryClaimSinceAsync("digest", tenant, Start.AddHours(1), Start, ct));
        Assert.True(await store.TryClaimSinceAsync("digest", tenant, Start.AddDays(1), Start.AddDays(1), ct));
    }

    [Fact]
    public async Task Claim_WritesARunningRecordThatSaveReplacesWithTheResult()
    {
        var store = await StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        Assert.True(store.IsDurable);
        Assert.Null(await store.GetAsync("digest", tenant, ct));

        await store.TryClaimAsync("digest", tenant, Start, Interval, ct);
        var running = await store.GetAsync("digest", tenant, ct);
        Assert.Equal(new ScheduledTriggerRunRecord("digest", tenant, Start, null, ScheduledTriggerOutcome.Running), running);

        var finished = new ScheduledTriggerRunRecord("digest", tenant, Start, Start.AddSeconds(3), ScheduledTriggerOutcome.Failed, "boom");
        await store.SaveAsync(finished, ct);
        Assert.Equal(finished, await store.GetAsync("digest", tenant, ct));
        Assert.Contains(finished, await store.ListAsync(ct));

        // A claim after a finished run starts a new running record and clears the error.
        Assert.True(await store.TryClaimAsync("digest", tenant, Start.AddMinutes(30), Interval, ct));
        var again = await store.GetAsync("digest", tenant, ct);
        Assert.Equal(ScheduledTriggerOutcome.Running, again!.LastOutcome);
        Assert.Null(again.LastError);
        Assert.Null(again.LastFinishedAt);
    }
}

/// <summary>Runs <see cref="ScheduledTriggerRunStoreTests"/> against a real MongoDB.</summary>
public sealed class MongoScheduledTriggerRunStoreIntegrationTests : ScheduledTriggerRunStoreTests
{
    private IMongoDatabase? _database;

    protected override async Task<IScheduledTriggerRunStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_sched"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoScheduledTriggerRunStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}

/// <summary>Runs <see cref="ScheduledTriggerRunStoreTests"/> against a real PostgreSQL.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresScheduledTriggerRunStoreIntegrationTests : ScheduledTriggerRunStoreTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IScheduledTriggerRunStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresScheduledTriggerRunStore(_dataSource);
    }

    [Fact]
    public async Task Claim_RemovesTheRowsOfTriggersThatStoppedRunningThirtyDaysAfterTheirInterval()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync() as PostgresScheduledTriggerRunStore;
        if (store is null)
        {
            Assert.Skip("PostgreSQL is not reachable.");
        }

        var tenant = $"tenant-{Guid.NewGuid():N}";
        var start = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        var interval = TimeSpan.FromMinutes(10);
        Assert.True(await store.TryClaimAsync("stopped", tenant, start, interval, ct));
        Assert.True(await store.TryClaimAsync("running-on", tenant, start, interval, ct));

        // Inside the retention nothing goes, even for a claim of another trigger much later in the same window.
        Assert.True(await store.TryClaimAsync("running-on", tenant, start.AddDays(29), interval, ct));
        Assert.Contains(await store.ListAsync(ct), record => record.TriggerName == "stopped" && record.TenantId == tenant);

        // Thirty days after the interval of its last claim ended, the next claim (of any trigger) removes the row.
        Assert.True(await store.TryClaimAsync("running-on", tenant, start.AddDays(31), interval, ct));
        var records = await store.ListAsync(ct);
        Assert.DoesNotContain(records, record => record.TriggerName == "stopped" && record.TenantId == tenant);
        Assert.Contains(records, record => record.TriggerName == "running-on" && record.TenantId == tenant);
    }

    [Fact]
    public async Task PurgeExpiredAsync_RemovesOnlyTheExpiredRows()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = await CreateStoreAsync() as PostgresScheduledTriggerRunStore;
        if (store is null)
        {
            Assert.Skip("PostgreSQL is not reachable.");
        }

        var tenant = $"tenant-{Guid.NewGuid():N}";
        var start = new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
        await store.TryClaimAsync("old", tenant, start, TimeSpan.FromMinutes(10), ct);
        await store.TryClaimAsync("recent", tenant, start.AddDays(20), TimeSpan.FromMinutes(10), ct);

        Assert.Equal(0, await store.PurgeExpiredAsync(start.AddDays(30), ct));
        Assert.Equal(1, await store.PurgeExpiredAsync(start.AddDays(31), ct));
        var names = (await store.ListAsync(ct)).Where(record => record.TenantId == tenant).Select(record => record.TriggerName);
        Assert.Equal(["recent"], names);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}
