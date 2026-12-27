using Lari.AI.ContractTests;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Core.Billing.Domain;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

[Collection("MongoDB usage paging")]
public sealed class MongoUsageAggregationOracleTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoEmbeddingUsageStore? _ledger;
    private MongoGenerationUsageStore? _generation;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_usage_oracle"));
        if (_database is null) return;
        _ledger = new MongoEmbeddingUsageStore(_database);
        _generation = new MongoGenerationUsageStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await _ledger.MigrateAsync(CancellationToken.None);
                await _generation.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    [Fact]
    public async Task LedgerAggregationEqualsTheFold()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerAggregationEqualsTheFoldAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerReconciliationEqualsTheFold()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerReconciliationEqualsTheFoldAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerSumByBrandEqualsTheFold()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerSumByBrandEqualsTheFoldAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerRowsKeepTheAgentName()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerRowsKeepTheAgentNameAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerRowsKeepTheServiceTier()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerRowsKeepTheServiceTierAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerDeleteBeforeHonoursTheLimitAndTheTenant()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerDeleteBeforeHonoursTheLimitAndTheTenantAsync(_ledger!);
    }

    [Fact]
    public async Task LedgerUpdateCostsRewritesTheCostFieldsInPlace()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.LedgerUpdateCostsRewritesTheCostFieldsInPlaceAsync(_ledger!);
    }

    [Fact]
    public async Task DeleteByIdsRemovesTheListedRowsOfTheTenant()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.DeleteByIdsRemovesTheListedRowsOfTheTenantAsync(_ledger!, _generation!);
    }

    [Fact]
    public async Task GenerationAggregationEqualsTheFold()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.GenerationAggregationEqualsTheFoldAsync(_generation!);
    }

    [Fact]
    public async Task GenerationKeysetPagingAndDeleteBefore()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await UsageAggregationContract.GenerationKeysetPagingAndDeleteBeforeAsync(_generation!);
    }

    /// <summary>
    /// The decimal check of the spec: a ledger cost is stored as Decimal128 (so <c>$sum</c> adds it), not as a string. A string would sum to zero
    /// without an error, which the oracle test would also catch; this names the cause.
    /// </summary>
    [Fact]
    public async Task CostIsStoredAsDecimal128()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        var tenant = $"t-{Guid.NewGuid():N}";
        await _ledger!.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Cost: 0.25m, Timestamp: UsageAggregationContract.Day0), TestContext.Current.CancellationToken);
        var document = await _database.GetCollection<BsonDocument>("lari_embedding_usage")
            .Find(new BsonDocument("TenantId", tenant)).FirstAsync(TestContext.Current.CancellationToken);
        Assert.Equal(BsonType.Decimal128, document["Cost"].BsonType);
    }
}

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresUsageAggregationOracleTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task LedgerAggregationEqualsTheFold()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerAggregationEqualsTheFoldAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerReconciliationEqualsTheFold()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerReconciliationEqualsTheFoldAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerSumByBrandEqualsTheFold()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerSumByBrandEqualsTheFoldAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerRowsKeepTheAgentName()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerRowsKeepTheAgentNameAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerRowsKeepTheServiceTier()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerRowsKeepTheServiceTierAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerDeleteBeforeHonoursTheLimitAndTheTenant()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerDeleteBeforeHonoursTheLimitAndTheTenantAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task LedgerUpdateCostsRewritesTheCostFieldsInPlace()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.LedgerUpdateCostsRewritesTheCostFieldsInPlaceAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task DeleteByIdsRemovesTheListedRowsOfTheTenant()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.DeleteByIdsRemovesTheListedRowsOfTheTenantAsync(
            new PostgresEmbeddingUsageStore(_dataSource), new PostgresGenerationUsageStore(_dataSource));
    }

    [Fact]
    public async Task GenerationAggregationEqualsTheFold()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.GenerationAggregationEqualsTheFoldAsync(new PostgresGenerationUsageStore(_dataSource));
    }

    [Fact]
    public async Task GenerationKeysetPagingAndDeleteBefore()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsageAggregationContract.GenerationKeysetPagingAndDeleteBeforeAsync(new PostgresGenerationUsageStore(_dataSource));
    }
}
