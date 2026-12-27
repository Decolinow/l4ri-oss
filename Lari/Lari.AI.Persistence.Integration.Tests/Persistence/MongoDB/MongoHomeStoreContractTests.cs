using Lari.AI.ContractTests;
using Lari.AI.Persistence.MongoDB.Home;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="HomeStoreContractTests"/> suite against a real MongoDB instance (Docker-backed).</summary>
public sealed class MongoHomeStoreContractTests : HomeStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<HomeStores?> CreateStoresAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_home_contract"));
        if (_database is null)
        {
            return null;
        }

        var grants = new MongoHomeEntityGrantStore(_database);
        var audit = new MongoHomeAuditStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
        {
            await grants.MigrateAsync(CancellationToken.None);
            await audit.MigrateAsync(CancellationToken.None);
        }))
        {
            _database = null;
            return null;
        }

        return new HomeStores(new MongoHomeConnectionStore(_database), grants, new MongoHomeLimitsStore(_database), audit);
    }

    protected override async ValueTask DisposeStoresAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}
