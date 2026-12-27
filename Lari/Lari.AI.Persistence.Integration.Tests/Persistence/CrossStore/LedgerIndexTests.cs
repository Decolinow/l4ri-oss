using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Conversations;
using MongoDB.Bson;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The index sets of the usage stores. The ledger needs no new index (every new read is a tenant and time-range read served by the
/// existing indexes, and each index slows the hottest write path of the product); the generation store gets the keyset index.
/// </summary>
[Collection("MongoDB usage paging")]
public sealed class MongoLedgerIndexTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_ledger_idx"));
        if (_database is null) return;
        var ledger = new MongoEmbeddingUsageStore(_database);
        var generation = new MongoGenerationUsageStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await ledger.MigrateAsync(CancellationToken.None);
                await generation.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    private async Task<List<string>> IndexNamesAsync(string collection)
        => (await (await _database!.GetCollection<BsonDocument>(collection).Indexes.ListAsync(Ct)).ToListAsync(Ct))
            .Select(index => index["name"].AsString).ToList();

    [Fact]
    public async Task TheLedgerKeepsItsTwoIndexes()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        var names = await IndexNamesAsync("lari_embedding_usage");
        Assert.Equal(3, names.Count); // _id, (tenant, timestamp desc) and (tenant, timestamp, id)
        Assert.Contains("ix_tenant_timestamp_id", names);
    }

    [Fact]
    public async Task TheGenerationStoreHasTheKeysetIndex()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        Assert.Contains("ix_tenant_timestamp_id", await IndexNamesAsync("lari_generation_usage"));
    }

    [Fact]
    public async Task TheRunEventStoreHasNoIndexOnTheRunIdAlone()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        var events = _database.GetCollection<BsonDocument>("agent_run_events");
        await events.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("RunId")), cancellationToken: Ct);

        await new Lari.AI.Persistence.MongoDB.Runs.MongoAgentRunEventStore(_database).MigrateAsync(Ct);
        await new Lari.AI.Persistence.MongoDB.Runs.MongoAgentRunEventStore(_database).MigrateAsync(Ct);

        var names = await IndexNamesAsync("agent_run_events");
        Assert.DoesNotContain("RunId_1", names);
        Assert.Contains("RunId_1_Sequence_-1", names);
    }

    [Fact]
    public async Task MigrationIsIdempotent()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await new MongoGenerationUsageStore(_database).MigrateAsync(Ct);
        await new MongoEmbeddingUsageStore(_database).MigrateAsync(Ct);
        Assert.Single((await IndexNamesAsync("lari_generation_usage")), name => name == "ix_tenant_timestamp_id");
    }
}

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresLedgerIndexTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    private async Task<List<string>> IndexNamesAsync(string table)
    {
        await using var connection = await _dataSource!.OpenConnectionAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE tablename = @table ORDER BY indexname", connection);
        command.Parameters.AddWithValue("table", table);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));
        return names;
    }

    [Fact]
    public async Task TheUsageTablesHaveTheKeysetIndex()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        // Reading through each store creates its table and indexes on first use.
        await new PostgresEmbeddingUsageStore(_dataSource).ListPageAsync("none", null, null, null, 1, Ct);
        await new PostgresGenerationUsageStore(_dataSource).ListPageAsync("none", null, null, null, 1, Ct);

        // The primary key and the keyset index, which also serves the tenant and time-range reads.
        Assert.Equal(
            ["ix_lari_embedding_usage_page", "lari_embedding_usage_pkey"],
            await IndexNamesAsync("lari_embedding_usage"));
        Assert.Contains("ix_lari_generation_usage_page", await IndexNamesAsync("lari_generation_usage"));
    }

    [Fact]
    public async Task TheDayWindowOfTheLedgerAndTheSessionsUsesAnIndexScanOnLargeTables()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        var ledger = new PostgresEmbeddingUsageStore(_dataSource);
        var sessions = new PostgresChatSessionStore(_dataSource);
        await ledger.ListPageAsync("none", null, null, null, 1, Ct);
        await sessions.ListPageAsync("none", null, null, null, 1, Ct);
        var prefix = $"agg-{Guid.NewGuid():N}";
        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        try
        {
            await ExecuteAsync(connection,
                $"INSERT INTO lari_embedding_usage (id, tenant_id, recorded_at, data) SELECT gen_random_uuid(), '{prefix}-' || (g % 10), now() - (g || ' seconds')::interval, '{{}}'::jsonb FROM generate_series(1, 100000) g");
            await ExecuteAsync(connection, "ANALYZE lari_embedding_usage");

            var plan = await ExplainAsync(connection,
                $"SELECT count(*) FROM lari_embedding_usage WHERE tenant_id = '{prefix}-3' AND recorded_at >= now() - interval '2000 seconds' AND recorded_at < now()");

            Assert.DoesNotContain("Seq Scan", plan);
        }
        finally
        {
            await ExecuteAsync(connection, $"DELETE FROM lari_embedding_usage WHERE tenant_id LIKE '{prefix}-%'");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string> ExplainAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand("EXPLAIN " + sql, connection);
        var lines = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) lines.Add(reader.GetString(0));
        return string.Join('\n', lines);
    }
}
