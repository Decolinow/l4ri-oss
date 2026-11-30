using Lari.AI.ContractTests.Retrieval;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.Retrieval;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="RagCatalogStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresRagCatalogStoreContractTests : RagCatalogStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IRagCatalogStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresRagCatalogStore(_dataSource);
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
