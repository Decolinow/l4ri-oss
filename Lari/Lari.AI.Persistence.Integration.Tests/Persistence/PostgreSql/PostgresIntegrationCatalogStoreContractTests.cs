using Lari.AI.ContractTests.Integrations;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Persistence.PostgreSql.Integrations;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="IntegrationCatalogStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresIntegrationCatalogStoreContractTests : IntegrationCatalogStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IIntegrationCatalogStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresIntegrationCatalogStore(_dataSource);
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
