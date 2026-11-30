using Lari.AI.ContractTests.Identity;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Identity;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="LoginAttemptStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoLoginAttemptStoreContractTests : LoginAttemptStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<ILoginAttemptStore?> CreateStoreAsync(TimeProvider clock, TimeSpan entryLifetime)
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_login_attempts_contract"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoLoginAttemptStore(_database, clock, entryLifetime);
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
