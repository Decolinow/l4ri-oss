using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Modules;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// runs the exact same shared contract suite that
/// validates <c>MongoModuleConfigStoreContractTests</c> against the new
/// PostgreSQL adapter â€” proves <see cref="IModuleConfigStore"/> is
/// genuinely backend-agnostic rather than assumed to be.
/// </summary>
public sealed class PostgresModuleConfigStoreContractTests : ModuleConfigStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IModuleConfigStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresModuleConfigStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await using var connection = await _dataSource.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                "DROP TABLE IF EXISTS lari_module_config", connection);
            await command.ExecuteNonQueryAsync();
            await _dataSource.DisposeAsync();
        }
    }
}
