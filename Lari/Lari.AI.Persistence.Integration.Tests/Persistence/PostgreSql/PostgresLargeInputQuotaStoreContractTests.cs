using Lari.AI.ContractTests.Conversations;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Persistence.PostgreSql.Conversations;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="LargeInputQuotaStoreContractTests"/> suite against a real PostgreSQL instance (skipped when none is reachable).</summary>
[Collection("PostgreSQL chat input quota table")]
public sealed class PostgresLargeInputQuotaStoreContractTests : LargeInputQuotaStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ILargeInputQuotaStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresLargeInputQuotaStore(_dataSource);
    }

    // Another replica: a second store object over the same database.
    protected override Task<ILargeInputQuotaStore?> CreateSecondInstanceAsync(ILargeInputQuotaStore first)
        => Task.FromResult<ILargeInputQuotaStore?>(new PostgresLargeInputQuotaStore(_dataSource!));

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_chat_input_usage", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
