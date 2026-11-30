using Lari.AI.ContractTests.Billing;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Billing;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BudgetReservationStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoBudgetReservationStoreContractTests : BudgetReservationStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IBudgetReservationStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_budget_hold_store_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoBudgetReservationStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    // Another replica: a second store object over the same database (no state is shared in the process).
    protected override Task<IBudgetReservationStore?> CreateSecondInstanceAsync(IBudgetReservationStore first)
        => Task.FromResult<IBudgetReservationStore?>(new MongoBudgetReservationStore(_database!));

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
