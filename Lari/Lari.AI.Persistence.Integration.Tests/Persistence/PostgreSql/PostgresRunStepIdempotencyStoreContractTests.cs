using Lari.AI.ContractTests.Runs;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.PostgreSql.Runs;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RunStepIdempotencyStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
public sealed class PostgresRunStepIdempotencyStoreContractTests : RunStepIdempotencyStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IRunStepIdempotencyStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresRunStepIdempotencyStore(_dataSource, TestBeginLease);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_run_step_idempotency", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
