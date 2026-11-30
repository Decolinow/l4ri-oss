using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Runs;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RunStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection("PostgreSQL run tables")]
public sealed class PostgresRunStoreContractTests : RunStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IRunStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresRunStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_agent_runs, lari_run_steps", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
