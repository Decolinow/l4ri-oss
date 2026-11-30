using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="TenantMembershipStoreContractTests"/> suite against a real PostgreSQL instance (Docker-backed). Every test
/// uses its own tenant ids, so the shared <c>lari_tenant_memberships</c> table is left in place.
/// </summary>
[Collection(PostgresStoreTables.CollectionName)]
public sealed class PostgresTenantMembershipStoreContractTests : TenantMembershipStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<ITenantMembershipStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresTenantMembershipStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await _dataSource.DisposeAsync();
        }
    }
}
