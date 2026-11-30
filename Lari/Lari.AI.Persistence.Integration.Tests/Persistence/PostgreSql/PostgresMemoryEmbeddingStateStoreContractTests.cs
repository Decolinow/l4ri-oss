using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryEmbeddingStateStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryEmbeddingStateStoreContractTests : MemoryEmbeddingStateStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryEmbeddingStateStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryEmbeddingStateStore(_dataSource);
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
