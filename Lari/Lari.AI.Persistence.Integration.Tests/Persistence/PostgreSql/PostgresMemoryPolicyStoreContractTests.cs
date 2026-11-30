using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryPolicyStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryPolicyStoreContractTests : MemoryPolicyStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryPolicyStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryPolicyStore(_dataSource);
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

/// <summary>Runs the shared <see cref="MemoryAuditStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryAuditStoreContractTests : MemoryAuditStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryAuditStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryAuditStore(_dataSource);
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
