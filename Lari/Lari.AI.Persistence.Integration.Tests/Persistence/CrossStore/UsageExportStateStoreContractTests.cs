using Lari.AI.ContractTests;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary><see cref="UsageExportStateStoreContract"/> against MongoDB. Needs Docker (or a reachable MongoDB); the tests skip when it is not reachable.</summary>
[Collection("MongoDB usage paging")]
public sealed class MongoUsageExportStateStoreContractTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoUsageExportStateStore? _store;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_usage_export"));
        if (_database is null) return;
        _store = new MongoUsageExportStateStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    private MongoUsageExportStateStore Store()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        return _store!;
    }

    [Fact]
    public Task ADayStateRoundTripsFieldByField() => UsageExportStateStoreContract.ADayStateRoundTripsFieldByFieldAsync(Store());

    [Fact]
    public Task ANullRolledAtStaysNull() => UsageExportStateStoreContract.ANullRolledAtStaysNullAsync(Store());

    [Fact]
    public Task ASaveReplacesTheStateOfTheSameDayAndDataset() => UsageExportStateStoreContract.ASaveReplacesTheStateOfTheSameDayAndDatasetAsync(Store());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageExportStateStoreContract.ListsHonourTheRangeAndTheTenantAsync(Store());

    [Fact]
    public Task InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThose() => UsageExportStateStoreContract.InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThoseAsync(Store());

    [Fact]
    public Task TheStatusRoundTripsAndIsEmptyForAnUnknownTenant() => UsageExportStateStoreContract.TheStatusRoundTripsAndIsEmptyForAnUnknownTenantAsync(Store());
}

/// <summary><see cref="UsageExportStateStoreContract"/> against PostgreSQL. Needs Docker (or a reachable PostgreSQL); the tests skip when it is not reachable.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresUsageExportStateStoreContractTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    private PostgresUsageExportStateStore Store()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        return new PostgresUsageExportStateStore(_dataSource);
    }

    [Fact]
    public Task ADayStateRoundTripsFieldByField() => UsageExportStateStoreContract.ADayStateRoundTripsFieldByFieldAsync(Store());

    [Fact]
    public Task ANullRolledAtStaysNull() => UsageExportStateStoreContract.ANullRolledAtStaysNullAsync(Store());

    [Fact]
    public Task ASaveReplacesTheStateOfTheSameDayAndDataset() => UsageExportStateStoreContract.ASaveReplacesTheStateOfTheSameDayAndDatasetAsync(Store());

    [Fact]
    public Task ListsHonourTheRangeAndTheTenant() => UsageExportStateStoreContract.ListsHonourTheRangeAndTheTenantAsync(Store());

    [Fact]
    public Task InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThose() => UsageExportStateStoreContract.InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThoseAsync(Store());

    [Fact]
    public Task TheStatusRoundTripsAndIsEmptyForAnUnknownTenant() => UsageExportStateStoreContract.TheStatusRoundTripsAndIsEmptyForAnUnknownTenantAsync(Store());
}
