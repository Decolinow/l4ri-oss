using Lari.AI.ContractTests;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Billing;
using Npgsql;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BudgetStoreContractTests"/> suite against a real PostgreSQL instance.</summary>
public sealed class PostgresBudgetStoreContractTests : BudgetStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IBudgetStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresBudgetStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_budgets", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
