using Lari.AI.ContractTests;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="SystemSettingsStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
public sealed class PostgresSystemSettingsStoreContractTests : SystemSettingsStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ISystemSettingsStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresSystemSettingsStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }
}
