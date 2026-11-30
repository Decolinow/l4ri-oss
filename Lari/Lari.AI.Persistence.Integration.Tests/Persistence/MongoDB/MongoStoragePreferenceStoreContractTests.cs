using Lari.AI.ContractTests;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Persistence.MongoDB.Modules;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs the shared <see cref="StoragePreferenceStoreContractTests"/> suite
/// against a real MongoDB instance.
/// </summary>
public sealed class MongoStoragePreferenceStoreContractTests : StoragePreferenceStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IStoragePreferenceStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_storage_pref"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoStoragePreferenceStore(_database);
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
