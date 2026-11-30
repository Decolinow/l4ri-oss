using Lari.AI.ContractTests.BackgroundActions;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Persistence.PostgreSql.BackgroundActions;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BackgroundActionStoreContractTests"/> suite against a real PostgreSQL instance (skipped when none is reachable).</summary>
[Collection("PostgreSQL background action tables")]
public sealed class PostgresBackgroundActionStoreContractTests : BackgroundActionStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IBackgroundActionStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresBackgroundActionStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_background_actions", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
