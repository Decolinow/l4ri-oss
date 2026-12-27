using Lari.AI.ContractTests;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Persistence.PostgreSql.UserMedia;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="UserMediaRecordStoreContractTests"/> suite against a real PostgreSQL instance (skipped when none is
/// reachable). The fixed <c>lari_user_media</c> and <c>lari_user_media_leases</c> tables are dropped when the test finishes.
/// </summary>
[Collection("PostgreSQL user media tables")]
public sealed class PostgresUserMediaRecordStoreContractTests : UserMediaRecordStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IUserMediaRecordStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresUserMediaRecordStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_user_media; DROP TABLE IF EXISTS lari_user_media_leases;", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
