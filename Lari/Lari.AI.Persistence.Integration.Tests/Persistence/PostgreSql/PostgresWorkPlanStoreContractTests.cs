using Lari.AI.ContractTests.Plans;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.PostgreSql.Plans;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="WorkPlanStoreContractTests"/> suite against a real PostgreSQL instance (skipped when none is reachable).</summary>
[Collection("PostgreSQL work plan tables")]
public sealed class PostgresWorkPlanStoreContractTests : WorkPlanStoreContractTests
{
    private NpgsqlDataSource? _dataSource;
    private PostgresWorkPlanStore? _postgresStore;

    protected override async Task<IWorkPlanStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : _postgresStore = new PostgresWorkPlanStore(_dataSource);
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_work_plans, lari_work_plan_events", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentWriters_OneUpdateWinsAndEventSequencesHaveNoGap()
    {
        if (_postgresStore is null) Assert.Skip("PostgreSQL is not reachable.");
        await WorkPlanStoreRaces.AssertAsync(_postgresStore!, TestContext.Current.CancellationToken);
    }
}

/// <summary>The settings contract against a real PostgreSQL instance.</summary>
[Collection("PostgreSQL work plan tables")]
public sealed class PostgresPlanSettingsStoreContractTests : PlanSettingsStoreContractTests, IAsyncDisposable
{
    private NpgsqlDataSource? _dataSource;

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_plan_settings", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    protected override async Task<IPlanSettingsStore?> CreateStoreAsync()
    {
        _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        return _dataSource is null ? null : new PostgresPlanSettingsStore(_dataSource);
    }
}
