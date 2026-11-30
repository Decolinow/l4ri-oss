using Lari.AI.ContractTests.Billing;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.PostgreSql.Billing;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BudgetReservationStoreContractTests"/> suite against a real PostgreSQL instance (skipped when none is reachable).</summary>
[Collection("PostgreSQL budget hold tables")]
public sealed class PostgresBudgetReservationStoreContractTests : BudgetReservationStoreContractTests
{
    private NpgsqlDataSource? _dataSource;

    protected override async Task<IBudgetReservationStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresBudgetReservationStore(_dataSource);
    }

    // Another replica: a second store object over the same database.
    protected override Task<IBudgetReservationStore?> CreateSecondInstanceAsync(IBudgetReservationStore first)
        => Task.FromResult<IBudgetReservationStore?>(new PostgresBudgetReservationStore(_dataSource!));

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_budget_holds", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }
}
