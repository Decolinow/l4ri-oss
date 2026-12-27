using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.MongoDB.Statistics;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Statistics;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The MongoDB statistics source against a real MongoDB: the database size equals <c>dbStats</c>, the biggest collections are sorted and at
/// most five, the tenant rows count only the tenant, the growth has fourteen days with the rows of each day, and a command over the timeout
/// becomes an unavailable card.
/// </summary>
[Collection("MongoDB usage paging")]
public sealed class MongoStorageStatisticsSourceTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IMongoDatabase? _database;
    private MongoEmbeddingUsageStore? _ledger;
    private MongoChatSessionStore? _sessions;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_storage_stats"));
        if (_database is null) return;
        _ledger = new MongoEmbeddingUsageStore(_database);
        _sessions = new MongoChatSessionStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await _ledger.MigrateAsync(CancellationToken.None);
                await _sessions.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    private static StorageStatisticsContext Context(string tenant, bool host) => new(tenant, host, Now, new StatusThresholds());

    private async Task SeedAsync(string tenant, int rowsToday, int rowsTwoDaysAgo)
    {
        for (var i = 0; i < rowsToday; i++)
        {
            await _ledger!.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Now.AddMinutes(-i)), Ct);
        }

        for (var i = 0; i < rowsTwoDaysAgo; i++)
        {
            await _ledger!.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Now.AddDays(-2).AddMinutes(-i)), Ct);
        }
    }

    [Fact]
    public async Task DatabaseSizeEqualsDbStats()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await SeedAsync("t-size", 3, 0);

        var card = await new MongoStorageStatisticsSource(_database).CollectAsync(Context("t-size", host: true), Ct);
        var stats = await _database.RunCommandAsync<BsonDocument>(new BsonDocument("dbStats", 1), cancellationToken: Ct);

        Assert.Equal(StorageSourceState.Ok, card.State);
        Assert.Equal(stats["dataSize"].ToDouble(), card.Totals.Single(metric => metric.Key == "dataSize").Value);
    }

    [Fact]
    public async Task BiggestCollectionsAreSortedAndAtMostFive()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        for (var i = 0; i < 7; i++)
        {
            await _database.GetCollection<BsonDocument>($"extra_{i}").InsertOneAsync(new BsonDocument("blob", new string('x', 2000 * (i + 1))), cancellationToken: Ct);
        }

        var card = await new MongoStorageStatisticsSource(_database).CollectAsync(Context("t-big", host: true), Ct);

        var rows = card.Tables.Single(table => table.Key == "biggestCollections").Rows;
        Assert.True(rows.Count is > 0 and <= 5);
        var sizes = rows.Select(row => (long)row["storageSize"]!).ToList();
        Assert.Equal(sizes.OrderByDescending(size => size), sizes);
    }

    [Fact]
    public async Task TenantRowsCountOnlyTheTenant()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await SeedAsync("t-mine", 4, 0);
        await SeedAsync("t-other", 9, 0);

        var card = await new MongoStorageStatisticsSource(_database).CollectAsync(Context("t-mine", host: false), Ct);

        Assert.Equal(4d, card.Totals.Single(metric => metric.Key == "ledgerRows").Value);
        Assert.DoesNotContain(card.Totals, metric => metric.Scope == StatusScope.Host);
    }

    [Fact]
    public async Task GrowthPerDayHasFourteenDaysAndCountsTheRowsOfEachDay()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await SeedAsync("t-growth", 3, 5);
        await _sessions!.UpsertAsync(new ChatSession(Guid.NewGuid(), "t-growth", Now.AddDays(-1)), Ct);

        var card = await new MongoStorageStatisticsSource(_database).CollectAsync(Context("t-growth", host: false), Ct);

        var growth = card.Tables.Single(table => table.Key == "growthPerDay").Rows;
        Assert.Equal(14, growth.Count);
        Assert.Equal("2026-11-26", growth[^1]["day"]);
        Assert.Equal(3L, growth[^1]["ledger"]);
        Assert.Equal(5L, growth[^3]["ledger"]);
        Assert.Equal(1L, growth[^2]["sessions"]);
    }

    [Fact]
    public async Task ACommandOverTheTimeoutBecomesUnavailable()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");

        var card = await new MongoStorageStatisticsSource(_database, TimeSpan.FromMilliseconds(1)).CollectAsync(Context("t-slow", host: true), Ct);

        Assert.Equal(StorageSourceState.Unavailable, card.State);
    }
}

/// <summary>The PostgreSQL statistics source against a real PostgreSQL, with the same expectations as the MongoDB source.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresStorageStatisticsSourceTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    private static StorageStatisticsContext Context(string tenant, bool host) => new(tenant, host, Now, new StatusThresholds());

    private async Task SeedAsync(string tenant, int rowsToday, int rowsTwoDaysAgo)
    {
        var ledger = new PostgresEmbeddingUsageStore(_dataSource!);
        for (var i = 0; i < rowsToday; i++)
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Now.AddMinutes(-i)), Ct);
        }

        for (var i = 0; i < rowsTwoDaysAgo; i++)
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.ChatCompletion, 1, Timestamp: Now.AddDays(-2).AddMinutes(-i)), Ct);
        }
    }

    [Fact]
    public async Task DatabaseSizeEqualsPgDatabaseSize()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await SeedAsync($"t-{Guid.NewGuid():N}", 2, 0);

        var card = await new PostgresStorageStatisticsSource(_dataSource).CollectAsync(Context("t-size", host: true), Ct);

        await using var command = _dataSource.CreateCommand("SELECT pg_database_size(current_database())");
        var size = Convert.ToDouble(await command.ExecuteScalarAsync(Ct));
        var reported = card.Totals.Single(metric => metric.Key == "databaseSize").Value;
        Assert.InRange(reported, size * 0.9, size * 1.1);
    }

    [Fact]
    public async Task BiggestCollectionsAreSortedAndAtMostFive()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await SeedAsync($"t-{Guid.NewGuid():N}", 2, 0);

        var card = await new PostgresStorageStatisticsSource(_dataSource).CollectAsync(Context("t-big", host: true), Ct);

        var rows = card.Tables.Single(table => table.Key == "largestRelations").Rows;
        Assert.True(rows.Count is > 0 and <= 5);
        var sizes = rows.Select(row => (long)row["totalSize"]!).ToList();
        Assert.Equal(sizes.OrderByDescending(size => size), sizes);
    }

    [Fact]
    public async Task TenantRowsCountOnlyTheTenant()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        var mine = $"t-{Guid.NewGuid():N}";
        await SeedAsync(mine, 4, 0);
        await SeedAsync($"t-{Guid.NewGuid():N}", 9, 0);

        var card = await new PostgresStorageStatisticsSource(_dataSource).CollectAsync(Context(mine, host: false), Ct);

        Assert.Equal(4d, card.Totals.Single(metric => metric.Key == "ledgerRows").Value);
        Assert.DoesNotContain(card.Totals, metric => metric.Scope == StatusScope.Host);
    }

    [Fact]
    public async Task GrowthPerDayHasFourteenDaysAndCountsTheRowsOfEachDay()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        var tenant = $"t-{Guid.NewGuid():N}";
        await SeedAsync(tenant, 3, 5);
        await new PostgresChatSessionStore(_dataSource).UpsertAsync(new ChatSession(Guid.NewGuid(), tenant, Now.AddDays(-1)), Ct);

        var card = await new PostgresStorageStatisticsSource(_dataSource).CollectAsync(Context(tenant, host: false), Ct);

        var growth = card.Tables.Single(table => table.Key == "growthPerDay").Rows;
        Assert.Equal(14, growth.Count);
        Assert.Equal("2026-11-26", growth[^1]["day"]);
        Assert.Equal(3L, growth[^1]["ledger"]);
        Assert.Equal(5L, growth[^3]["ledger"]);
        Assert.Equal(1L, growth[^2]["sessions"]);
    }

    [Fact]
    public async Task ACommandOverTheTimeoutBecomesUnavailable()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");

        // A fast server answers within any small timeout, so the ledger is locked to make the count wait.
        await SeedAsync("t-slow", rowsToday: 1, rowsTwoDaysAgo: 0);
        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE lari_embedding_usage IN ACCESS EXCLUSIVE MODE", connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(Ct);
        }

        var card = await new PostgresStorageStatisticsSource(_dataSource, TimeSpan.FromMilliseconds(200)).CollectAsync(Context("t-slow", host: true), Ct);

        Assert.Equal(StorageSourceState.Unavailable, card.State);
        await transaction.RollbackAsync(Ct);
    }
}
