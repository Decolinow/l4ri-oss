using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Modules;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="CapabilityBackendBindingStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
public sealed class PostgresCapabilityBackendBindingStoreContractTests : CapabilityBackendBindingStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ICapabilityBackendBindingStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresCapabilityBackendBindingStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_capability_backend_bindings", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
