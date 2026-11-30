using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="MemoryPolicyTemplateStoreContractTests"/> suite
/// against a real PostgreSQL instance.
/// </summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresMemoryPolicyTemplateStoreContractTests : MemoryPolicyTemplateStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IMemoryPolicyTemplateStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresMemoryPolicyTemplateStore(_dataSource);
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
