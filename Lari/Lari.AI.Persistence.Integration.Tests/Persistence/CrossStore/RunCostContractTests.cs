using Lari.AI.ContractTests;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The shared <see cref="RunCostContract"/> (the cost column of the run history) against a real MongoDB.</summary>
[Collection("MongoDB usage paging")]
public sealed class MongoRunCostContractTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoEmbeddingUsageStore? _ledger;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_run_cost"));
        if (_database is null) return;
        _ledger = new MongoEmbeddingUsageStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _ledger.MigrateAsync(CancellationToken.None))) _database = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    [Fact]
    public async Task SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindow()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await RunCostContract.SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindowAsync(_ledger!);
    }
}

/// <summary>The same contract against a real PostgreSQL.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresRunCostContractTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindow()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await RunCostContract.SumsThePricedRowsOfEachRunPerCurrencyInsideTheWindowAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }
}
