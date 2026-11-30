using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Conversations;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Runtime.Billing.Application;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Cursor contract shared by every durable usage store: ties, windows, tenant isolation, analytics totals.</summary>
internal static class UsagePagingContract
{
    public static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static EmbeddingUsageRecord Row(string tenant, DateTimeOffset at, int tokens = 4)
        => new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.RagIngest, tokens, Timestamp: at, Cost: 0.25m);

    public static async Task<List<EmbeddingUsageRecord>> ReadAllAsync(
        IEmbeddingUsageStore store, string tenant, DateTimeOffset? since, DateTimeOffset? until, int pageSize)
    {
        var all = new List<EmbeddingUsageRecord>();
        UsagePageCursor? cursor = null;
        for (;;)
        {
            var page = await store.ListPageAsync(tenant, since, until, cursor, pageSize, Ct);
            Assert.True(page.Count <= pageSize);
            all.AddRange(page);
            if (page.Count < pageSize) return all;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }

    /// <summary>Every purpose (including the unpriced-generation marker) is stored and read back as itself, and a purpose filter finds it.</summary>
    public static async Task LedgerKeepsEveryPurposeAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var purposes = Enum.GetValues<EmbeddingUsagePurpose>();
        var written = purposes
            .Select((purpose, index) => new EmbeddingUsageRecord(Guid.NewGuid(), tenant, purpose, 3, Timestamp: T0.AddMinutes(index), Cost: 0m, IsEstimated: index % 2 == 1))
            .ToArray();
        foreach (var row in written) await store.RecordAsync(row, Ct);

        var read = await ReadAllAsync(store, tenant, null, null, 1000);

        Assert.Equal(written.Select(r => (r.Id, r.Purpose)), read.Select(r => (r.Id, r.Purpose)));
        // The estimate flag survives the round trip (and a row without it stays unflagged).
        Assert.Equal(written.Select(r => (r.Id, r.IsEstimated)), read.Select(r => (r.Id, r.IsEstimated)));
        Assert.Contains(read, r => r.IsEstimated);
        Assert.Contains(read, r => !r.IsEstimated);
        Assert.Contains(read, r => r.Purpose == EmbeddingUsagePurpose.GenerationUnpriced);
        Assert.Equal(purposes.Length, read.Select(r => r.Purpose).Distinct().Count());
    }

    public static async Task LedgerTiesWindowAndTenantsAsync(IEmbeddingUsageStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var tied = Enumerable.Range(0, 2_500).Select(_ => Row(tenant, T0)).ToArray();
        foreach (var row in tied) await store.RecordAsync(row, Ct);
        var before = Row(tenant, T0.AddDays(-2));
        var edgeStart = Row(tenant, T0.AddDays(-1));
        var edgeEnd = Row(tenant, T0.AddDays(1));
        var after = Row(tenant, T0.AddDays(2));
        foreach (var row in new[] { before, edgeStart, edgeEnd, after, Row(other, T0), Row(other, T0.AddHours(1)) })
            await store.RecordAsync(row, Ct);

        var everything = await ReadAllAsync(store, tenant, null, null, 1000);
        Assert.Equal(2_504, everything.Count);
        Assert.Equal(2_504, everything.Select(r => r.Id).Distinct().Count());
        Assert.All(everything, r => Assert.Equal(tenant, r.TenantId));
        Assert.Equal(everything.Select(r => r.Timestamp).Order(), everything.Select(r => r.Timestamp));
        Assert.Equal(before.Id, everything[0].Id);
        Assert.Equal(after.Id, everything[^1].Id);

        // Reading again returns the same total order.
        Assert.Equal(everything.Select(r => r.Id), (await ReadAllAsync(store, tenant, null, null, 333)).Select(r => r.Id));

        // since and until are inclusive.
        var windowed = await ReadAllAsync(store, tenant, T0.AddDays(-1), T0.AddDays(1), 1000);
        Assert.Equal(2_502, windowed.Count);
        Assert.Contains(windowed, r => r.Id == edgeStart.Id);
        Assert.Contains(windowed, r => r.Id == edgeEnd.Id);
        Assert.DoesNotContain(windowed, r => r.Id == before.Id || r.Id == after.Id);
    }

    public static async Task LedgerReportTotalsBeyondOldCapAsync(IEmbeddingUsageStore ledger, IChatSessionStore sessions)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        const int rows = 5_600;
        for (var i = 0; i < rows; i++) await ledger.RecordAsync(Row(tenant, T0.AddSeconds(i % 40), tokens: 1 + i % 3), Ct);

        var service = new UsageAnalyticsService(sessions, ledger);
        var report = await service.GetReportAsync(tenant, T0.AddDays(-1), T0.AddDays(1), Ct);

        var expectedTokens = Enumerable.Range(0, rows).Sum(i => 1L + i % 3);
        Assert.Equal(expectedTokens, report.TotalTokens);
        Assert.Equal(rows * 0.25m, report.TotalCost);
        Assert.Equal(expectedTokens, report.DailyBuckets.Sum(b => b.TotalTokens));
        Assert.False(report.LedgerTruncated);
    }

    public static ChatSession Session(string tenant, DateTimeOffset at)
        => new(Guid.NewGuid(), tenant, at, "u") { DefaultAgentId = AgentId.Create(), TotalUsage = new TokenUsage(2, 0), TotalCost = 0.1m };

    public static async Task SessionTiesWindowAndTenantsAsync(IChatSessionStore store)
    {
        var tenant = $"t-{Guid.NewGuid():N}";
        var other = $"o-{Guid.NewGuid():N}";
        var tied = Enumerable.Range(0, 2_500).Select(_ => Session(tenant, T0)).ToArray();
        foreach (var session in tied) await store.UpsertAsync(session, Ct);
        var older = Session(tenant, T0.AddDays(-1));
        var newer = Session(tenant, T0.AddDays(1));
        var outside = Session(tenant, T0.AddDays(3));
        foreach (var session in new[] { older, newer, outside, Session(other, T0) }) await store.UpsertAsync(session, Ct);

        async Task<List<ChatSession>> ReadAll(DateTimeOffset? since, DateTimeOffset? until, int pageSize)
        {
            var all = new List<ChatSession>();
            UsagePageCursor? cursor = null;
            for (;;)
            {
                var page = await store.ListPageAsync(tenant, since, until, cursor, pageSize, Ct);
                Assert.True(page.Count <= pageSize);
                all.AddRange(page);
                if (page.Count < pageSize) return all;
                cursor = new UsagePageCursor(page[^1].CreatedAt, page[^1].Id);
            }
        }

        var everything = await ReadAll(null, null, 1000);
        Assert.Equal(2_503, everything.Count);
        Assert.Equal(2_503, everything.Select(s => s.Id).Distinct().Count());
        Assert.All(everything, s => Assert.Equal(tenant, s.TenantId));
        Assert.Equal(outside.Id, everything[0].Id);
        Assert.Equal(older.Id, everything[^1].Id);
        Assert.Equal(everything.Select(s => s.CreatedAt).OrderDescending(), everything.Select(s => s.CreatedAt));
        Assert.Equal(everything.Select(s => s.Id), (await ReadAll(null, null, 777)).Select(s => s.Id));

        var windowed = await ReadAll(T0.AddDays(-1), T0.AddDays(1), 1000);
        Assert.Equal(2_502, windowed.Count);
        Assert.Contains(windowed, s => s.Id == older.Id);
        Assert.Contains(windowed, s => s.Id == newer.Id);
        Assert.DoesNotContain(windowed, s => s.Id == outside.Id);
    }
}

[Collection("MongoDB usage paging")]
public sealed class MongoUsagePagingTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoEmbeddingUsageStore? _ledger;
    private MongoChatSessionStore? _sessions;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_usage_page"));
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

    [Fact]
    public async Task Ledger_PagesTiesWindowsAndTenantsExactlyOnce()
    {
        if (_ledger is null) Assert.Skip("MongoDB is not reachable.");
        await UsagePagingContract.LedgerTiesWindowAndTenantsAsync(_ledger);
    }

    [Fact]
    public async Task Ledger_KeepsEveryPurpose_IncludingUnpricedGeneration()
    {
        if (_ledger is null) Assert.Skip("MongoDB is not reachable.");
        await UsagePagingContract.LedgerKeepsEveryPurposeAsync(_ledger);
    }

    [Fact]
    public async Task Sessions_PageTiesWindowsAndTenantsExactlyOnce()
    {
        if (_sessions is null) Assert.Skip("MongoDB is not reachable.");
        await UsagePagingContract.SessionTiesWindowAndTenantsAsync(_sessions);
    }

    [Fact]
    public async Task AnalyticsReport_CountsMoreThanFiveThousandLedgerRows()
    {
        if (_ledger is null || _sessions is null) Assert.Skip("MongoDB is not reachable.");
        await UsagePagingContract.LedgerReportTotalsBeyondOldCapAsync(_ledger, _sessions);
    }

    [Fact]
    public async Task Migration_IsIdempotentAndTheCursorQueriesUseTheNewIndexes()
    {
        if (_database is null || _ledger is null || _sessions is null) Assert.Skip("MongoDB is not reachable.");
        await _ledger.MigrateAsync(Ct);
        await _sessions.MigrateAsync(Ct);

        var ledgerIndexes = await (await _database.GetCollection<BsonDocument>("lari_embedding_usage").Indexes.ListAsync(Ct)).ToListAsync(Ct);
        var sessionIndexes = await (await _database.GetCollection<BsonDocument>("chat_sessions").Indexes.ListAsync(Ct)).ToListAsync(Ct);
        Assert.Single(ledgerIndexes, index => index["name"] == "ix_tenant_timestamp_id");
        Assert.Single(sessionIndexes, index => index["name"] == "ix_tenant_created_id_desc");

        var tenant = $"t-{Guid.NewGuid():N}";
        var cursor = new UsagePageCursor(UsagePagingContract.T0, Guid.NewGuid());
        var ledgerFilter = MongoEmbeddingUsageStore.BuildPageFilter(tenant, UsagePagingContract.T0.AddDays(-1), UsagePagingContract.T0.AddDays(1), cursor)
            .Render(new RenderArgs<EmbeddingUsageRecord>(BsonSerializer.LookupSerializer<EmbeddingUsageRecord>(), BsonSerializer.SerializerRegistry));
        var ledgerPlan = await ExplainAsync("lari_embedding_usage", ledgerFilter, new BsonDocument { { "Timestamp", 1 }, { "_id", 1 } });
        Assert.Contains("IXSCAN", ledgerPlan);
        Assert.Contains("ix_tenant_timestamp_id", ledgerPlan);
        Assert.DoesNotContain("COLLSCAN", ledgerPlan);

        var sessionFilter = MongoChatSessionStore.BuildPageFilter(tenant, UsagePagingContract.T0.AddDays(-1), UsagePagingContract.T0.AddDays(1), cursor)
            .Render(new RenderArgs<ChatSession>(BsonSerializer.LookupSerializer<ChatSession>(), BsonSerializer.SerializerRegistry));
        var sessionPlan = await ExplainAsync("chat_sessions", sessionFilter, new BsonDocument { { "CreatedAt", -1 }, { "_id", -1 } });
        Assert.Contains("IXSCAN", sessionPlan);
        Assert.Contains("ix_tenant_created_id_desc", sessionPlan);
        Assert.DoesNotContain("COLLSCAN", sessionPlan);
    }

    private async Task<string> ExplainAsync(string collection, BsonDocument filter, BsonDocument sort)
    {
        var command = new BsonDocument
        {
            { "explain", new BsonDocument { { "find", collection }, { "filter", filter }, { "sort", sort }, { "limit", 1000 } } },
            { "verbosity", "queryPlanner" }
        };
        var result = await _database!.RunCommandAsync<BsonDocument>(command, cancellationToken: Ct);
        return result["queryPlanner"]["winningPlan"].ToJson();
    }
}

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresUsagePagingTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task Ledger_PagesTiesWindowsAndTenantsExactlyOnce()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsagePagingContract.LedgerTiesWindowAndTenantsAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task Ledger_KeepsEveryPurpose_IncludingUnpricedGeneration()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsagePagingContract.LedgerKeepsEveryPurposeAsync(new PostgresEmbeddingUsageStore(_dataSource));
    }

    [Fact]
    public async Task Ledger_KeepsTiesThatDifferOnlyBelowAMicrosecond()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        var store = new PostgresEmbeddingUsageStore(_dataSource);
        var tenant = $"t-{Guid.NewGuid():N}";
        // Ticks are 100 ns; the column keeps microseconds, so these rows tie in the column but not in the record.
        var rows = Enumerable.Range(0, 30).Select(i => UsagePagingContract.Row(tenant, UsagePagingContract.T0.AddTicks(i % 10))).ToArray();
        foreach (var row in rows) await store.RecordAsync(row, Ct);

        var read = await UsagePagingContract.ReadAllAsync(store, tenant, null, null, 7);

        Assert.Equal(30, read.Count);
        Assert.Equal(30, read.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public async Task AnalyticsReport_CountsMoreThanFiveThousandLedgerRows()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsagePagingContract.LedgerReportTotalsBeyondOldCapAsync(
            new PostgresEmbeddingUsageStore(_dataSource), new PostgresChatSessionStore(_dataSource));
    }

    [Fact]
    public async Task InitializationIsIdempotentAndTheCursorQueryUsesAnIndexScanOnLargeTables()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        var ledger = new PostgresEmbeddingUsageStore(_dataSource);
        var sessions = new PostgresChatSessionStore(_dataSource);
        var prefix = $"perf-{Guid.NewGuid():N}";
        await using var connection = await _dataSource.OpenConnectionAsync(Ct);
        try
        {
            // A second store instance runs the CREATE ... IF NOT EXISTS statements again.
            await new PostgresEmbeddingUsageStore(_dataSource).ListPageAsync("none", null, null, null, 1, Ct);
            await new PostgresChatSessionStore(_dataSource).ListPageAsync("none", null, null, null, 1, Ct);
            await ledger.ListPageAsync("none", null, null, null, 1, Ct);
            await sessions.ListPageAsync("none", null, null, null, 1, Ct);

            await ExecuteAsync(connection,
                $"INSERT INTO lari_embedding_usage (id, tenant_id, recorded_at, data) SELECT gen_random_uuid(), '{prefix}-' || (g % 10), now() - (g || ' seconds')::interval, '{{}}'::jsonb FROM generate_series(1, 100000) g");
            await ExecuteAsync(connection,
                $"INSERT INTO lari_chat_sessions (id, tenant_id, created_at, data) SELECT gen_random_uuid(), '{prefix}-' || (g % 10), now() - (g || ' seconds')::interval, '{{}}'::jsonb FROM generate_series(1, 100000) g");
            await ExecuteAsync(connection, "ANALYZE lari_embedding_usage; ANALYZE lari_chat_sessions");

            var ledgerPlan = await ExplainAsync(connection,
                $"SELECT data FROM lari_embedding_usage WHERE tenant_id = '{prefix}-3' AND (recorded_at, id) > (now() - interval '50000 seconds', '00000000-0000-0000-0000-000000000000'::uuid) ORDER BY recorded_at, id LIMIT 1000");
            Assert.Contains("ix_lari_embedding_usage_page", ledgerPlan);
            Assert.DoesNotContain("Seq Scan", ledgerPlan);

            var sessionPlan = await ExplainAsync(connection,
                $"SELECT data FROM lari_chat_sessions WHERE tenant_id = '{prefix}-3' AND (created_at, id) < (now() - interval '50000 seconds', 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid) ORDER BY created_at DESC, id DESC LIMIT 1000");
            Assert.Contains("ix_lari_chat_sessions_page", sessionPlan);
            Assert.DoesNotContain("Seq Scan", sessionPlan);

            var indexCount = await ScalarAsync(connection,
                "SELECT count(*) FROM pg_indexes WHERE indexname IN ('ix_lari_embedding_usage_page', 'ix_lari_chat_sessions_page')");
            Assert.Equal(2L, indexCount);
        }
        finally
        {
            await ExecuteAsync(connection, $"DELETE FROM lari_embedding_usage WHERE tenant_id LIKE '{prefix}-%'; DELETE FROM lari_chat_sessions WHERE tenant_id LIKE '{prefix}-%'");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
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

[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresSessionPagingTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task Sessions_PageTiesWindowsAndTenantsExactlyOnce()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await UsagePagingContract.SessionTiesWindowAndTenantsAsync(new PostgresChatSessionStore(_dataSource));
    }
}
