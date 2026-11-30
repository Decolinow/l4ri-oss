using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The ledger insert is idempotent on the row id (the outbox replay may write a row the first attempt already stored), and the
/// fields added to the ledger row survive a round trip through the store.
/// </summary>
internal static class LedgerIdempotentInsertContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task SameIdTwiceIsStoredOnceAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var row = new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 10, Timestamp: UsagePagingContract.T0, Cost: 1m);

        await store.RecordAsync(row, Ct);
        await store.RecordAsync(row, Ct);
        await store.RecordAsync(row with { Tokens = 99 }, Ct); // the replay of the same id never overwrites

        var stored = Assert.Single(await UsagePagingContract.ReadAllAsync(store, tenant, null, null, 100));
        Assert.Equal(10, stored.Tokens);
    }

    public static async Task NewFieldsRoundTripAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var row = new EmbeddingUsageRecord(
            Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 50, "u", "s", "r", "a", "anthropic", "claude", 0.5m, "EUR",
            UsagePagingContract.T0, null, 30, 20, 4, 5, false, true, true,
            ReasoningTokens: 7, CacheWrite1hTokens: 3, Executor: "claude-code", RootRunId: "root", RepricedAt: UsagePagingContract.T0.AddDays(1));
        var plain = new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, 5, Timestamp: UsagePagingContract.T0.AddMinutes(1));

        await store.RecordAsync(row, Ct);
        await store.RecordAsync(plain, Ct);

        var read = await UsagePagingContract.ReadAllAsync(store, tenant, null, null, 100);
        Assert.Equal(row, read[0]);
        Assert.Equal(plain, read[1]);
        Assert.Null(read[1].Cost);
        Assert.Null(read[1].Executor);
        Assert.Null(read[1].RepricedAt);
    }
}

[Collection("MongoDB usage paging")]
public sealed class MongoLedgerIdempotentInsertTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoEmbeddingUsageStore? _ledger;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_ledger_idem"));
        if (_database is null) return;
        _ledger = new MongoEmbeddingUsageStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _ledger.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            _ledger = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    [Fact]
    public async Task TheSameRowIdWrittenTwiceIsStoredOnce()
    {
        if (_ledger is null) Assert.Skip("MongoDB is not reachable.");
        await LedgerIdempotentInsertContract.SameIdTwiceIsStoredOnceAsync(_ledger);
    }

    [Fact]
    public async Task TheNewLedgerFieldsRoundTrip()
    {
        if (_ledger is null) Assert.Skip("MongoDB is not reachable.");
        await LedgerIdempotentInsertContract.NewFieldsRoundTripAsync(_ledger);
    }
}

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresLedgerIdempotentInsertTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task TheSameRowIdWrittenTwiceIsStoredOnce()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await LedgerIdempotentInsertContract.SameIdTwiceIsStoredOnceAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task TheNewLedgerFieldsRoundTrip()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await LedgerIdempotentInsertContract.NewFieldsRoundTripAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }
}
