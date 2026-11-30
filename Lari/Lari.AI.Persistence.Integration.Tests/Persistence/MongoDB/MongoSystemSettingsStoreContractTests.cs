using Lari.AI.ContractTests;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="SystemSettingsStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoSystemSettingsStoreContractTests : SystemSettingsStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ISystemSettingsStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_systemsettings"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoSystemSettingsStore(_database);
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
