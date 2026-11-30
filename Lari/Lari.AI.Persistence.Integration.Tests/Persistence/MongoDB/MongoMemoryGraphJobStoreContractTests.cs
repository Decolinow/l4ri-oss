using Lari.AI.ContractTests;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryGraphJobStoreContractTests"/> suite against a real MongoDB instance.</summary>
public sealed class MongoMemoryGraphJobStoreContractTests : MemoryGraphJobStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<IMemoryGraphJobStore?> CreateStoreAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_graph_jobs"));
        if (_database is null)
        {
            return null;
        }

        var store = new MongoMemoryGraphJobStore(_database);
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
