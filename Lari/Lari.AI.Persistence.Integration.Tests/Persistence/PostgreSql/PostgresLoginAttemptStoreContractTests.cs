using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="LoginAttemptStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresLoginAttemptStoreContractTests : LoginAttemptStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ILoginAttemptStore?> CreateStoreAsync(TimeProvider clock, TimeSpan entryLifetime)
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresLoginAttemptStore(_dataSource, clock, entryLifetime);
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
