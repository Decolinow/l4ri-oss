using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="AccessProfileStoreContractTests"/> suite against a real PostgreSQL instance (Docker-backed).</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresAccessProfileStoreContractTests : AccessProfileStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IAccessProfileStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresAccessProfileStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoreTables.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}
