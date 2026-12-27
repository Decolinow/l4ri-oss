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
    public Task SumsMatchTheFoldOfTheRows() => UsageRollupStoreContract.SumsMatchTheFoldOfTheRowsAsync(Store());

    [Fact]
    public Task MergedRowsGiveTheSameReport() => UsageRollupStoreContract.MergedRowsGiveTheSameReportAsync(Store());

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
    public async Task ADayLargerThanOneDocumentRoundTripsAndReplaces()
    {
        var store = Store();
        var ct = TestContext.Current.CancellationToken;
        var day = new DateOnly(2026, 3, 11);
        // Above the row count of one day document, and far above what fits in 16 MB.
        var rows = Enumerable.Range(0, 110_000).Select(index => UsageRollupStoreContract.Row("t-large", day, index)).ToArray();
        UsageRollupDay Rolled(IReadOnlyList<UsageRollupRow> values)
            => new("t-large", day, UsageRollupSchema.Current, values.Count, 0, DateTimeOffset.UtcNow, values);

        await store.ReplaceDayAsync(Rolled(rows), ct);
        var read = await store.ListRowsAsync("t-large", [day], ct);
        Assert.Equal(rows.Length, read.Count);
        Assert.Equal(rows[0], read[0]);
        Assert.Equal(rows[^1], read[^1]);
        var merged = await store.MergeRowsAsync("t-large", [day], ct);
        Assert.Equal(rows.Sum(row => row.Measures.Tokens), merged.Totals.Sum(row => row.Measures.Tokens));
        Assert.All(merged.Daily, row => Assert.Equal(day, row.Day));
        Assert.Equal(rows.Length, Assert.Single(await store.ListDayStatesAsync("t-large", day, day, ct)).LedgerRows);

        // Each replace leaves at most the parts of this and of the previous version, and a smaller day reads only its own rows.
        await store.ReplaceDayAsync(Rolled(rows), ct);
        await store.ReplaceDayAsync(Rolled(rows), ct);
        var parts = _database!.GetCollection<global::MongoDB.Bson.BsonDocument>("lari_usage_rollup_parts");
        Assert.Equal(22, await parts.CountDocumentsAsync(global::MongoDB.Bson.BsonDocument.Parse("{}"), cancellationToken: ct));
        await store.ReplaceDayAsync(Rolled(rows[..3]), ct);
        await store.ReplaceDayAsync(Rolled(rows[..3]), ct);
        Assert.Equal(3, (await store.ListRowsAsync("t-large", [day], ct)).Count);
        Assert.Equal(0, await parts.CountDocumentsAsync(global::MongoDB.Bson.BsonDocument.Parse("{}"), cancellationToken: ct));
    }

    [Fact]
    public async Task AReaderNeverSeesHalfOfALargeDayWhileItIsReplaced()
    {
        var store = Store();
        var ct = TestContext.Current.CancellationToken;
        var day = new DateOnly(2026, 3, 12);
        UsageRollupDay Rolled(int count) => new("t-race", day, UsageRollupSchema.Current, count, 0, DateTimeOffset.UtcNow,
            Enumerable.Range(0, count).Select(index => UsageRollupStoreContract.Row("t-race", day, index)).ToArray());
        await store.ReplaceDayAsync(Rolled(25_000), ct);

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 4; i++) await store.ReplaceDayAsync(Rolled(i % 2 == 0 ? 31_000 : 25_000), ct);
        }, ct);
        while (!writer.IsCompleted)
        {
            var count = (await store.ListRowsAsync("t-race", [day], ct)).Count;
            Assert.True(count is 25_000 or 31_000, $"read {count} rows");
        }

        await writer;
    }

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
    public Task SumsMatchTheFoldOfTheRows() => UsageRollupStoreContract.SumsMatchTheFoldOfTheRowsAsync(Store());

    [Fact]
    public Task MergedRowsGiveTheSameReport() => UsageRollupStoreContract.MergedRowsGiveTheSameReportAsync(Store());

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
