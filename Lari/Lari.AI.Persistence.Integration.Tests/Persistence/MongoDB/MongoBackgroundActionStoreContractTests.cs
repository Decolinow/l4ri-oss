using Lari.AI.ContractTests.BackgroundActions;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Persistence.MongoDB.BackgroundActions;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="BackgroundActionStoreContractTests"/> suite against a real MongoDB instance (skipped when none is reachable).</summary>
public sealed class MongoBackgroundActionStoreContractTests : BackgroundActionStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IBackgroundActionStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_background_action_store_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoBackgroundActionStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
            return null;
        }

        return store;
    }

    protected override async ValueTask DisposeStoreAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
