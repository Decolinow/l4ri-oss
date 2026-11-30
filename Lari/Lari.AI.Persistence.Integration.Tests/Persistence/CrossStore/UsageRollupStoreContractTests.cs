using Lari.AI.ContractTests;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// <see cref="UsageRollupStoreContract"/> against MongoDB, plus the 40,000-row guard that keeps a day document under the 16 MB
/// limit. Needs Docker (or a reachable MongoDB); the tests skip when it is not reachable.
/// </summary>
[Collection("MongoDB usage paging")]
public sealed class MongoUsageRollupStoreContractTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoUsageRollupStore? _store;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_usage_rollup"));
        if (_database is null) return;
        _store = new MongoUsageRollupStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    private MongoUsageRollupStore Store()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        return _store!;
    }

    [Fact]
    public Task RowsRoundTripFieldByField() => UsageRollupStoreContract.RowsRoundTripFieldByFieldAsync(Store());

    [Fact]
    public Task AnEmptyDayIsADay() => UsageRollupStoreContract.AnEmptyDayIsADayAsync(Store());

    [Fact]
    public Task ReReplaceClearsDirtyAndSwapsTheRows() => UsageRollupStoreContract.ReReplaceClearsDirtyAndSwapsTheRowsAsync(Store());

    [Fact]
    public Task MarkDirtyOfAnUnknownDayIsIgnored() => UsageRollupStoreContract.MarkDirtyOfAnUnknownDayIsIgnoredAsync(Store());

    [Fact]
    public Task ASchemaVersionMismatchReadsAsNotClean() => UsageRollupStoreContract.ASchemaVersionMismatchReadsAsNotCleanAsync(Store());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageRollupStoreContract.ListsHonourTheRangeAndTheTenantAsync(Store());

    [Fact]
    public Task TenantStateRoundTrips() => UsageRollupStoreContract.TenantStateRoundTripsAsync(Store());

    [Fact]
    public Task ReplaceIsAtomicUnderAConcurrentReader() => UsageRollupStoreContract.ReplaceIsAtomicUnderAConcurrentReaderAsync(Store());

    [Fact]
    public async Task ADayOverTheRowGuardIsRefused()
    {
        var store = Store();
        var rows = Enumerable.Range(0, MongoUsageRollupStore.MaxRowsPerDay + 1)
            .Select(index => UsageRollupStoreContract.Row("t-guard", new DateOnly(2026, 3, 10), index))
            .ToArray();
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.ReplaceDayAsync(
                new UsageRollupDay("t-guard", new DateOnly(2026, 3, 10), UsageRollupSchema.Current, 1, 0, DateTimeOffset.UtcNow, rows),
                TestContext.Current.CancellationToken));
        Assert.Empty(await store.ListDayStatesAsync("t-guard", new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), TestContext.Current.CancellationToken));
    }
}

/// <summary><see cref="UsageRollupStoreContract"/> against PostgreSQL. Needs Docker (or a reachable PostgreSQL); the tests skip when it is not reachable.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresUsageRollupStoreContractTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    private PostgresUsageRollupStore Store()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        return new PostgresUsageRollupStore(_dataSource);
    }

    [Fact]
    public Task RowsRoundTripFieldByField() => UsageRollupStoreContract.RowsRoundTripFieldByFieldAsync(Store());

    [Fact]
    public Task AnEmptyDayIsADay() => UsageRollupStoreContract.AnEmptyDayIsADayAsync(Store());

    [Fact]
    public Task ReReplaceClearsDirtyAndSwapsTheRows() => UsageRollupStoreContract.ReReplaceClearsDirtyAndSwapsTheRowsAsync(Store());

    [Fact]
    public Task MarkDirtyOfAnUnknownDayIsIgnored() => UsageRollupStoreContract.MarkDirtyOfAnUnknownDayIsIgnoredAsync(Store());

    [Fact]
    public Task ASchemaVersionMismatchReadsAsNotClean() => UsageRollupStoreContract.ASchemaVersionMismatchReadsAsNotCleanAsync(Store());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageRollupStoreContract.ListsHonourTheRangeAndTheTenantAsync(Store());

    [Fact]
    public Task TenantStateRoundTrips() => UsageRollupStoreContract.TenantStateRoundTripsAsync(Store());

    [Fact]
    public Task ReplaceIsAtomicUnderAConcurrentReader() => UsageRollupStoreContract.ReplaceIsAtomicUnderAConcurrentReaderAsync(Store());
}
