using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Lari.AI.Persistence.PostgreSql.Runs;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The most written tables keep no index that is only a prefix of another one, and an index an earlier version created is dropped.
/// Each run uses a schema of its own, so it does not race the classes that drop the shared tables.
/// </summary>
public sealed class PostgresRedundantIndexTests : IAsyncLifetime
{
    private readonly string _schema = $"lari_it_idx_{Guid.NewGuid():N}";
    private NpgsqlDataSource? _admin;
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _admin = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (_admin is null) return;
        await ExecuteAsync(_admin, $"CREATE SCHEMA {_schema}");
        _dataSource = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(IntegrationInfrastructure.PostgresConnectionString) { SearchPath = _schema }.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        if (_admin is null) return;
        await ExecuteAsync(_admin, $"DROP SCHEMA {_schema} CASCADE");
        await _admin.DisposeAsync();
    }

    [Fact]
    public async Task NewTablesHaveNoRedundantIndex()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await InitializeStoresAsync();

        await AssertIndexesAsync();
    }

    [Fact]
    public async Task TheRedundantIndexesOfAnExistingDatabaseAreDropped()
    {
        if (_dataSource is null) Assert.Skip("PostgreSQL is not reachable.");
        await InitializeStoresAsync();
        await ExecuteAsync(_dataSource, """
            CREATE INDEX IF NOT EXISTS ix_lari_run_events_run ON lari_agent_run_events (run_id);
            CREATE INDEX IF NOT EXISTS ix_lari_chat_messages_session ON lari_chat_messages (session_id, created_at DESC);
            CREATE INDEX IF NOT EXISTS ix_lari_embedding_usage_tenant ON lari_embedding_usage (tenant_id, recorded_at);
            CREATE INDEX IF NOT EXISTS ix_lari_generation_usage_tenant ON lari_generation_usage (tenant_id, recorded_at);
            """);

        await InitializeStoresAsync();

        await AssertIndexesAsync();
    }

    // New store instances: each creates its table and indexes on its first use.
    private async Task InitializeStoresAsync()
    {
        await new PostgresChatSessionStore(_dataSource!).ListPageAsync("none", null, null, null, 1, Ct);
        await new PostgresChatMessageStore(_dataSource!).GetHistoryAsync(Guid.NewGuid(), "none", 1, Ct);
        await new PostgresAgentRunEventStore(_dataSource!).GetByRunAsync(new AgentRunId(Guid.NewGuid()), cancellationToken: Ct);
        await new PostgresEmbeddingUsageStore(_dataSource!).ListPageAsync("none", null, null, null, 1, Ct);
        await new PostgresGenerationUsageStore(_dataSource!).ListPageAsync("none", null, null, null, 1, Ct);
    }

    private async Task AssertIndexesAsync()
    {
        var names = new List<string>();
        await using var connection = await _dataSource!.OpenConnectionAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT indexname FROM pg_indexes WHERE schemaname = @schema", connection);
        command.Parameters.AddWithValue("schema", _schema);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct)) names.Add(reader.GetString(0));

        Assert.Contains("ix_lari_run_events_run_sequence", names);
        Assert.Contains("ix_lari_chat_messages_session_seq", names);
        Assert.Contains("ix_lari_embedding_usage_page", names);
        Assert.Contains("ix_lari_generation_usage_page", names);
        Assert.DoesNotContain("ix_lari_run_events_run", names);
        Assert.DoesNotContain("ix_lari_chat_messages_session", names);
        Assert.DoesNotContain("ix_lari_embedding_usage_tenant", names);
        Assert.DoesNotContain("ix_lari_generation_usage_tenant", names);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
