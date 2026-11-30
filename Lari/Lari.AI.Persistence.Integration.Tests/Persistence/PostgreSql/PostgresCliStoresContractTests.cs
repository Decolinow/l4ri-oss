using Lari.AI.ContractTests.Agents;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Persistence.PostgreSql.Agents;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared approval contract against a real PostgreSQL: exactly-once consumption and the single live record per
/// operation depend on conditional statements and the unique <c>live_key</c>, which a mock cannot verify.
/// </summary>
public sealed class PostgresCliApprovalStoreContractTests : CliApprovalStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ICliApprovalStore?> CreateStoreAsync(TimeProvider clock)
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (_dataSource is null) return null;
        await using (var drop = _dataSource.CreateCommand("DROP TABLE IF EXISTS lari_cli_approvals")) await drop.ExecuteNonQueryAsync();
        return new PostgresCliApprovalStore(_dataSource, clock);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using (var drop = _dataSource.CreateCommand("DROP TABLE IF EXISTS lari_cli_approvals")) await drop.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}

/// <summary>Runs the shared session-lease contract against a real PostgreSQL.</summary>
public sealed class PostgresCliSessionStoreContractTests : CliSessionStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ICliSessionStore?> CreateStoreAsync(TimeProvider clock)
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (_dataSource is null) return null;
        await using (var drop = _dataSource.CreateCommand("DROP TABLE IF EXISTS lari_cli_sessions")) await drop.ExecuteNonQueryAsync();
        return new PostgresCliSessionStore(_dataSource, clock);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using (var drop = _dataSource.CreateCommand("DROP TABLE IF EXISTS lari_cli_sessions")) await drop.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
