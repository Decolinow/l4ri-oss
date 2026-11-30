using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.PostgreSql.Modules;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="StoragePreferenceStoreContractTests"/> suite
/// against a real PostgreSQL instance. The fixed <c>lari_storage_preferences</c>
/// table is dropped when the test finishes.
/// </summary>
[Collection(PostgresStoragePreferenceTable.CollectionName)]
public sealed class PostgresStoragePreferenceStoreContractTests : StoragePreferenceStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IStoragePreferenceStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresStoragePreferenceStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is not null)
        {
            await PostgresStoragePreferenceTable.DropAsync(_dataSource);
            await _dataSource.DisposeAsync();
        }
    }
}

internal static class PostgresStoragePreferenceTable
{
    public const string CollectionName = "PostgreSQL storage preference table";

    public static async Task DropAsync(NpgsqlDataSource dataSource)
    {
        await using var connection = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "DROP TABLE IF EXISTS lari_storage_preferences", connection);
        await command.ExecuteNonQueryAsync();
    }
}
