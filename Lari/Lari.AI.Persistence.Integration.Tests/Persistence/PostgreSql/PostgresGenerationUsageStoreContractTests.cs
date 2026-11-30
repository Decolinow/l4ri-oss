using Lari.AI.ContractTests;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Billing;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="GenerationUsageStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresGenerationUsageStoreContractTests : GenerationUsageStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IGenerationUsageStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresGenerationUsageStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_generation_usage", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
