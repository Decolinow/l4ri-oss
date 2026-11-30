using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="AccessProfileStoreContractTests"/> suite against a real MongoDB instance (Docker-backed).</summary>
public sealed class MongoAccessProfileStoreContractTests : AccessProfileStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IAccessProfileStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_access_profiles_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoAccessProfileStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => store.MigrateAsync(CancellationToken.None)))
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
